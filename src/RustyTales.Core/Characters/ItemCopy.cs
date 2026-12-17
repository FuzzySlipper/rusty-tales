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

    private readonly SortedDictionary<string, Value> _state;

    /// <summary>A copy holding <paramref name="state"/>, optional nested <paramref name="contents"/>, optional <paramref name="owner"/>, optional active <paramref name="conditions"/>, and optional per-copy inscribed <paramref name="inscribedSpells"/>; keys the item doesn't carry are dropped, and carried keys missing from it take the item's start values.</summary>
    public ItemCopy(
        Definition item,
        IReadOnlyDictionary<string, Value>? state = null,
        IReadOnlyList<ItemCopy?>? contents = null,
        string? owner = null,
        IReadOnlyList<ActiveCondition>? conditions = null,
        IReadOnlyList<string>? inscribedSpells = null)
    {
        Item = item;
        _state = new SortedDictionary<string, Value>(StringComparer.Ordinal);
        foreach ((string key, Value start) in ItemStates.StartOf(item))
        {
            _state[key] = state is not null && state.TryGetValue(key, out Value given) ? given : start;
        }

        Contents = TrimContents(contents);
        Owner = string.IsNullOrWhiteSpace(owner) ? null : owner.Trim();
        Conditions = conditions is null || conditions.Count == 0
            ? EmptyConditions
            : conditions.Select(c => c.Copy()).ToArray();
        InscribedSpells = inscribedSpells is null
            ? null
            : inscribedSpells
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
    }

    public Definition Item { get; }

    /// <summary>Optional owner reference for this copy (for example <c>"party"</c>, <c>"actor:smith"</c>, or <c>"faction:britain"</c>; null when unowned).</summary>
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
    /// Per-copy inscribed spell IDs when this spellbook copy's spells were modified from its item definition's defaults;
    /// null when this copy uses the item definition's declared <c>spells</c> list unchanged.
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

    /// <summary>Returns a copy with <see cref="InscribedSpells"/> replaced, preserving identity, state, contents, owner, and conditions.</summary>
    public ItemCopy WithSpells(IReadOnlyList<string>? spellIds) =>
        new(Item, _state, Contents, Owner, Conditions, spellIds) { Identity = Identity };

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

    /// <summary>Builds a mutable <see cref="ConditionSet"/> snapshot of this copy's active conditions.</summary>
    public ConditionSet CopyConditionSet()
    {
        ConditionSet set = new();
        foreach (ActiveCondition entry in Conditions)
        {
            set.Apply(entry.Condition, entry.Expiry, entry.Values, entry.NextEmitGameMs, replaceValues: true, replaceExpiry: true);
        }

        return set;
    }

    /// <summary>Returns a copy with <see cref="Conditions"/> replaced from <paramref name="conditions"/>, preserving identity, state, contents, owner, and inscribed spells.</summary>
    public ItemCopy WithConditions(ConditionSet conditions) =>
        new(Item, _state, Contents, Owner, conditions.Entries, InscribedSpells) { Identity = Identity };

    /// <summary>Returns a copy with <see cref="Conditions"/> replaced, preserving identity, state, contents, owner, and inscribed spells.</summary>
    public ItemCopy WithConditions(IReadOnlyList<ActiveCondition>? conditions) =>
        new(Item, _state, Contents, Owner, conditions, InscribedSpells) { Identity = Identity };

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

    /// <summary>Total carried weight of this copy: its own item weight plus <see cref="ContainerWeightMultiplier"/> × <see cref="ContentsWeight"/>.</summary>
    public decimal TotalWeight => Creature.WeightOf(Item) + (Contents.Count == 0 ? 0m : ContainerWeightMultiplier * ContentsWeight);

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

    /// <summary>Returns a copy with <see cref="Contents"/> replaced, preserving identity, state, owner, conditions, and inscribed spells.</summary>
    public ItemCopy WithContents(IReadOnlyList<ItemCopy?> contents) =>
        new(Item, _state, contents, Owner, Conditions, InscribedSpells) { Identity = Identity };

    /// <summary>Returns a copy with <see cref="Owner"/> replaced, preserving identity, state, contents, conditions, and inscribed spells.</summary>
    public ItemCopy WithOwner(string? owner) =>
        new(Item, _state, Contents, owner, Conditions, InscribedSpells) { Identity = Identity };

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

    /// <summary>The copy with <paramref name="key"/> set to <paramref name="value"/>; unchanged when the item doesn't carry the key.</summary>
    public ItemCopy With(string key, Value value)
    {
        if (!_state.ContainsKey(key))
        {
            return this;
        }

        Dictionary<string, Value> state = new(_state, StringComparer.Ordinal) { [key] = value };
        return new ItemCopy(Item, state, Contents, Owner, Conditions, InscribedSpells) { Identity = Identity };
    }

    public ItemCopy WithIdentified(bool identified) => With(ItemStates.Identified, Value.Of(identified));

    public ItemCopy WithCursed(bool cursed) => With(ItemStates.Cursed, Value.Of(cursed));

    public ItemCopy WithCharges(int charges) => With(ItemStates.Charges, Value.Of(charges));

    /// <summary>A copy in its item's start state, unidentified when <paramref name="identified"/> is false and the item has an unknown_name.</summary>
    public static ItemCopy Default(Definition item, bool identified = true)
    {
        ItemCopy copy = new(item);
        return identified ? copy : copy.WithIdentified(false);
    }

    /// <summary>Whether every key holds the item's start value, the container is empty, no owner is set, no conditions are active, and no custom spellbook spells are inscribed, so the copy is written as its bare ID.</summary>
    public bool IsDefault => Owner is null && Contents.Count == 0 && Conditions.Count == 0 && InscribedSpells is null && ItemStates.StartOf(Item).All(entry => _state[entry.Key] == entry.Value);

    public string DisplayName => Identified ? ItemProperties.FormatDisplayName(this) : ItemProperties.UnknownName(Item) ?? Item.Name;

    public bool Equals(ItemCopy? other)
    {
        if (other is null
            || other.Item != Item
            || !string.Equals(other.Owner, Owner, StringComparison.Ordinal)
            || other._state.Count != _state.Count
            || other.Contents.Count != Contents.Count
            || other.Conditions.Count != Conditions.Count
            || (other.InscribedSpells is null) != (InscribedSpells is null)
            || (InscribedSpells is not null && other.InscribedSpells!.Count != InscribedSpells.Count)
            || !_state.All(entry => other._state.TryGetValue(entry.Key, out Value value) && value == entry.Value))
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

    /// <summary>The built-in keys and their types.</summary>
    public static IReadOnlyDictionary<string, ExprType> BuiltIn { get; } = new Dictionary<string, ExprType>(StringComparer.Ordinal)
    {
        [Identified] = ExprType.Boolean,
        [Cursed] = ExprType.Boolean,
        [Charges] = ExprType.Number,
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

        if (ItemProperties.IsCursed(item))
        {
            start[Cursed] = Value.Of(true);
        }

        if (ItemProperties.InitialCharges(item) is int charges)
        {
            start[Charges] = Value.Of(charges);
        }

        return start;
    }

    /// <summary>The keys whose value differs from the item's start, as JSON scalars; null when the copy is in its start state.</summary>
    public static Dictionary<string, JsonElement>? Changed(ItemCopy copy)
    {
        Dictionary<string, JsonElement>? changed = null;
        foreach ((string key, Value start) in StartOf(copy.Item))
        {
            Value value = copy.State[key];
            if (value != start)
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
    public static ItemCopy Read(Definition item, IEnumerable<KeyValuePair<string, JsonElement>> given, string at, Action<string, string> error)
    {
        IReadOnlyDictionary<string, Value> start = StartOf(item);
        Dictionary<string, Value> state = new(StringComparer.Ordinal);
        foreach ((string key, JsonElement element) in given)
        {
            if (!start.TryGetValue(key, out Value startValue))
            {
                string carried = start.Count == 0 ? $"{item.QualifiedId} carries no state." : $"{item.QualifiedId} carries: {string.Join(", ", start.Keys)}.";
                error($"{at}.{key}", $"'{key}' is not state this item carries. {carried} An item carries identified with unknown_name, cursed with cursed, charges with charges, and the item_state its \"state\" lists.");
                continue;
            }

            if (ReadValue(element, startValue.Type) is Value value)
            {
                state[key] = value;
            }
            else
            {
                error($"{at}.{key}", $"'{key}' is a {ExprTypes.Name(startValue.Type)}; give a JSON {ExprTypes.Name(startValue.Type)}.");
            }
        }

        return new ItemCopy(item, state);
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

        return path.Name switch
        {
            "id" => Value.Of(copy.Item.Id),
            "name" => Value.Of(copy.Item.Name),
            "kind" => Value.Of(copy.Item.Json.GetProperty("kind").GetString()!),
            "owner" => Value.Of(copy.Owner ?? "none"),
            "weight" => Value.Of(copy.Item.Json.GetProperty("weight").GetDecimal()),
            "cost" => Value.Of(copy.Item.Json.GetProperty("cost").GetDecimal()),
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

    public static decimal? DecayChance(Definition item) =>
        item.Json.TryGetProperty("decay_chance", out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal()
            : null;

    public static Definition? DecayTo(RuleSet rules, Definition item) =>
        rules.TryReference(item, "$.decay_to");

    public static bool HasCombatUse(Definition item) =>
        item.Json.TryGetProperty("combat_use", out JsonElement value) && value.ValueKind == JsonValueKind.Object;

    /// <summary>
    /// Whether <paramref name="copy"/> matches the plain default state for its
    /// definition and can serialize as a bare item ID string.
    /// </summary>
    public static bool HasDefaultState(ItemCopy copy) => copy.IsDefault;

    /// <summary>
    /// Applies one use to <paramref name="copy"/>: decrements charges if tracked,
    /// checks <c>decay_chance</c>, and returns the resulting copy (same item with
    /// updated charges, <c>decay_to</c> replacement, or <c>null</c> when consumed).
    /// </summary>
    public static (ItemCopy? Remaining, Definition? DecayedTo) ConsumeOneUse(
        RuleSet rules,
        ItemCopy copy,
        DiceRoller dice)
    {
        int? charges = copy.Charges;
        bool depleted = false;
        if (charges is int current)
        {
            charges = current - 1;
            depleted = charges <= 0;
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

    public IReadOnlyList<ItemCopy> Copies => _copies;

    public int Count => _copies.Count;

    public bool IsReadOnly => false;

    public Definition this[int index]
    {
        get => _copies[index].Item;
        set
        {
            Leaving(_copies[index]);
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
        _copies.RemoveAt(index);
    }

    public IEnumerator<Definition> GetEnumerator() => _copies.Select(copy => copy.Item).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
