using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// A campaign-wide runtime modifier: <paramref name="Value"/> scales (<c>multiply</c>) or adds to
/// (<c>add</c>) shop prices, experience awards or currency awards, optionally only where
/// <paramref name="On"/> names one of the award's keys. Keyed by <paramref name="Source"/>,
/// <paramref name="Scope"/> and <paramref name="On"/>.
/// </summary>
public sealed record CampaignModifier(string Source, string Scope, string? On, string Mode, decimal Value);

/// <summary>The campaign-wide runtime modifiers, in the order they were first set.</summary>
public sealed class ModifiersState
{
    public List<CampaignModifier> Entries { get; } = [];
}

/// <summary>A runtime modifier was set or cleared.</summary>
public sealed record ModifierFact(string Action, string Source, string? Scope, string? Target, string? Member, string? Mode, decimal? Value, int Removed = 0) : PlayFact
{
    public override string Kind => "modifier";

    public override string Describe() => Action == "set"
        ? $"Modifier from {Source}: {Scope}{(Target is null ? "" : $" {Target}")}{(Member is null ? "" : $" on {Member}")} {(Mode == "multiply" ? "x" : Value >= 0 ? "+" : "")}{Value?.ToString(CultureInfo.InvariantCulture)}."
        : $"Modifiers from {Source}{(Scope is null ? "" : $" ({Scope})")} cleared: {Removed}.";

    public override (string Key, object Value)? Details => ("modifier", new { action = Action, source = Source, scope = Scope, target = Target, member = Member, mode = Mode, value = Value, removed = Removed });
}

/// <summary>
/// Keyed runtime modifiers: the <c>set_modifier</c> and <c>clear_modifier</c> operations (data and
/// scripts), the campaign-wide <c>modifiers</c> save section for price, xp and loot modifiers, and
/// the per-character stat and check modifiers (<see cref="KeyedModifier"/>, saved with each
/// character). They complement the formula hooks: a price, xp or loot amount takes the hook's
/// multiplier first, then these.
/// </summary>
public sealed class ModifiersDomain : ITalesDomain
{
    public const string Price = "price";

    public const string Xp = "xp";

    public const string Loot = "loot";

    public static ModifiersSection Section { get; } = new();

    public string Id => "modifiers";

    public string Description => "Keyed runtime modifiers: set_modifier and clear_modifier by source tag over stats, checks, prices, XP and loot, saved with the game.";

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.Fact("modifier", "A runtime modifier was set, or a source's modifiers were cleared.");
        domain.ScriptOperation(new ScriptOperation(OperationTypes.SetModifier, (context, json) => Refused(Set(CampaignContext.Of(context), json))));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.ClearModifier, (context, json) => Clear(CampaignContext.Of(context), json)));
    }

    /// <summary>Applies a <c>set_modifier</c> operation; returns why it is refused, or null.</summary>
    public static string? Set(CampaignContext context, JsonElement op)
    {
        string source = Text(op, "source") ?? "";
        string scope = Text(op, "scope") ?? "";
        if (string.IsNullOrWhiteSpace(source))
        {
            return "set_modifier needs a source tag.";
        }

        if (!op.TryGetProperty("value", out JsonElement valueEl) || valueEl.ValueKind != JsonValueKind.Number || !valueEl.TryGetDecimal(out decimal value))
        {
            return $"set_modifier from '{source}' needs a number value.";
        }

        if (scope is KeyedModifier.StatScope or KeyedModifier.CheckScope)
        {
            return SetOnMembers(context, op, source, scope, value);
        }

        if (scope is not (Price or Xp or Loot))
        {
            return $"set_modifier scope '{scope}' is not stat, check, price, xp or loot.";
        }

        string mode = Text(op, "mode") ?? "multiply";
        if (mode is not ("multiply" or "add"))
        {
            return $"set_modifier mode '{mode}' is not multiply or add.";
        }

        if (mode == "multiply" && value < 0)
        {
            return $"set_modifier from '{source}': a multiply value must be nonnegative, but it is {value.ToString(CultureInfo.InvariantCulture)}.";
        }

        string? on = Text(op, "on");
        List<CampaignModifier> entries = context.State.Get(Section).Entries;
        CampaignModifier modifier = new(source, scope, on, mode, value);
        int existing = entries.FindIndex(entry => entry.Source == source && entry.Scope == scope && entry.On == on);
        if (existing >= 0)
        {
            entries[existing] = modifier;
        }
        else
        {
            entries.Add(modifier);
        }

        context.Emit(new ModifierFact("set", source, scope, on, null, mode, value));
        return null;
    }

    private static string? SetOnMembers(CampaignContext context, JsonElement op, string source, string scope, decimal value)
    {
        string? target = Text(op, "target");
        if (string.IsNullOrWhiteSpace(target))
        {
            return $"set_modifier from '{source}' ({scope}) needs a target: the {scope} it modifies.";
        }

        if (scope == KeyedModifier.StatScope && !context.Rules.Stats.ContainsKey(target))
        {
            return $"set_modifier from '{source}': '{target}' is not a stat; stats: {string.Join(", ", context.Rules.Stats.Keys.Order(StringComparer.Ordinal))}.";
        }

        if (scope == KeyedModifier.CheckScope)
        {
            if (context.Rules.Find(DefinitionTypes.Check, target, out _) is not Definition check)
            {
                return $"set_modifier from '{source}': '{target}' is not a check of the loaded modules.";
            }

            target = check.QualifiedId;
        }

        string? memberId = Text(op, "member");
        List<Character> members = memberId is null
            ? [.. context.Campaign.Party]
            : [.. context.Campaign.Party.Where(member => string.Equals(member.Id, memberId, StringComparison.Ordinal))];
        if (members.Count == 0)
        {
            return memberId is null
                ? $"set_modifier from '{source}': the party is empty."
                : $"set_modifier from '{source}': {ScriptMembers.Unknown(context.Campaign.Party, memberId, "party member")}";
        }

        foreach (Character member in members)
        {
            member.KeyedModifiers.RemoveAll(entry => entry.Source == source && entry.Scope == scope && entry.Target == target);
            member.KeyedModifiers.Add(new KeyedModifier(source, scope, target, value));
        }

        context.Emit(new ModifierFact("set", source, scope, target, memberId is null ? null : members[0].Name, "add", value));
        return null;
    }

    /// <summary>Applies a <c>clear_modifier</c> operation: removes what a source set, campaign-wide and from every party member.</summary>
    public static void Clear(CampaignContext context, JsonElement op)
    {
        string source = Text(op, "source") ?? "";
        string? scope = Text(op, "scope");
        int removed = context.State.Get(Section).Entries.RemoveAll(entry => entry.Source == source && (scope is null || entry.Scope == scope));
        foreach (Character member in context.Campaign.Party)
        {
            removed += member.KeyedModifiers.RemoveAll(entry => entry.Source == source && (scope is null || entry.Scope == scope));
        }

        context.Emit(new ModifierFact("clear", source, scope, null, null, null, null, removed));
    }

    /// <summary>
    /// <paramref name="amount"/> after the campaign's <paramref name="scope"/> modifiers whose
    /// <c>on</c> is unset or one of <paramref name="keys"/>: every multiplier, then every addition, never below 0.
    /// With none of them it is <paramref name="amount"/> unchanged. Rounding stays with the caller.
    /// </summary>
    public static decimal Apply(DomainState state, string scope, decimal amount, params string?[] keys)
    {
        if (state.Find(Section) is not ModifiersState modifiers || modifiers.Entries.Count == 0)
        {
            return amount;
        }

        List<CampaignModifier> applying = modifiers.Entries
            .Where(entry => entry.Scope == scope && (entry.On is null || keys.Contains(entry.On, StringComparer.Ordinal)))
            .ToList();
        if (applying.Count == 0)
        {
            return amount;
        }

        foreach (CampaignModifier entry in applying.Where(entry => entry.Mode == "multiply"))
        {
            amount = checked(amount * entry.Value);
        }

        foreach (CampaignModifier entry in applying.Where(entry => entry.Mode == "add"))
        {
            amount = checked(amount + entry.Value);
        }

        return Math.Max(0m, amount);
    }

    private static string? Text(JsonElement op, string field) =>
        op.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void Refused(string? why)
    {
        if (why is not null)
        {
            throw new Sdk.Scripts.ScriptRefusedException(why);
        }
    }
}

/// <summary>
/// The <c>modifiers</c> save section, version 1: the campaign-wide runtime modifiers,
/// <c>{ "entries": [{ "source", "scope", "on"?, "mode", "value" }] }</c>. Stat and check
/// modifiers are saved with each character (<c>keyed_modifiers</c>).
/// </summary>
public sealed class ModifiersSection : StateSection<ModifiersState>
{
    public override string Id => "modifiers";

    public override int Version => 1;

    public override ModifiersState Create() => new();

    public override void Write(Utf8JsonWriter writer, ModifiersState state)
    {
        if (state.Entries.Count == 0)
        {
            return;
        }

        writer.WriteStartArray("entries");
        foreach (CampaignModifier entry in state.Entries)
        {
            writer.WriteStartObject();
            writer.WriteString("source", entry.Source);
            writer.WriteString("scope", entry.Scope);
            if (entry.On is not null)
            {
                writer.WriteString("on", entry.On);
            }

            writer.WriteString("mode", entry.Mode);
            writer.WriteNumber("value", entry.Value);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    public override ModifiersState Read(JsonElement json, StateReadContext context)
    {
        ModifiersState state = new();
        foreach (JsonProperty property in json.EnumerateObject().Where(property => property.Name != "entries"))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not a modifiers field. Fields: entries.");
        }

        if (!json.TryGetProperty("entries", out JsonElement entries))
        {
            return state;
        }

        if (entries.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.entries", "entries must be a list of { source, scope, on?, mode, value }.");
            return state;
        }

        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            string at = $"$.entries[{index++}]";
            string? source = Field(entry, "source");
            string? scope = Field(entry, "scope");
            string? mode = Field(entry, "mode");
            if (string.IsNullOrWhiteSpace(source)
                || scope is not (ModifiersDomain.Price or ModifiersDomain.Xp or ModifiersDomain.Loot)
                || mode is not ("multiply" or "add")
                || !entry.TryGetProperty("value", out JsonElement valueEl) || valueEl.ValueKind != JsonValueKind.Number || !valueEl.TryGetDecimal(out decimal value))
            {
                context.Error(at, "A modifier needs a source, a scope of price, xp or loot, a mode of multiply or add, and a number value.");
                continue;
            }

            state.Entries.Add(new CampaignModifier(source, scope, Field(entry, "on"), mode, value));
        }

        return state;
    }

    private static string? Field(JsonElement entry, string name) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
