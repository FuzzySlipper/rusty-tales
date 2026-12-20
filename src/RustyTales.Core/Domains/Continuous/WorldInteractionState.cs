using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>A runtime ground pickup spawned at a 3D world pose carrying a full stateful <see cref="ItemCopy"/>.</summary>
public sealed class DroppedPickup
{
    public DroppedPickup(
        string id,
        string areaId,
        double x,
        double y,
        double z,
        ItemCopy copy,
        string? name = null,
        double collectRadius = 1.2,
        string? owner = null)
    {
        Id = id;
        AreaId = areaId;
        X = x;
        Y = y;
        Z = z;
        Copy = copy;
        CustomName = name;
        CollectRadius = collectRadius;
        Owner = owner;
    }

    public string Id { get; init; }

    public string AreaId { get; init; }

    public double X { get; init; }

    public double Y { get; init; }

    public double Z { get; init; }

    public ItemCopy Copy { get; set; }

    public string? CustomName { get; init; }

    public string Name => !string.IsNullOrWhiteSpace(CustomName) ? CustomName! : Copy.DisplayName;

    public string ItemId => Copy.Item.QualifiedId;

    public double CollectRadius { get; init; }

    public string? Owner { get; init; }
}

/// <summary>
/// Per-campaign saved state for 3D world-space interactables: opened containers/once-fixtures,
/// unlocked 3D doors/chests, disarmed traps, discovered perception-gated secrets, and dropped ground pickups.
/// </summary>
public sealed class WorldInteractionState
{
    /// <summary>Opened chests/containers or consumed once-only fixtures, keyed as "areaId@id".</summary>
    public HashSet<string> Opened { get; } = new(StringComparer.Ordinal);

    /// <summary>Unlocked 3D doors or containers, keyed as "areaId@id".</summary>
    public HashSet<string> Unlocked { get; } = new(StringComparer.Ordinal);

    /// <summary>Disarmed or already-sprung traps on 3D interactables, keyed as "areaId@id".</summary>
    public HashSet<string> DisarmedTraps { get; } = new(StringComparer.Ordinal);

    /// <summary>Perception-gated secrets discovered by the party, keyed as "areaId@id".</summary>
    public HashSet<string> DiscoveredSecrets { get; } = new(StringComparer.Ordinal);

    /// <summary>Runtime ground pickups dropped in continuous 3D areas (persisted).</summary>
    public List<DroppedPickup> DroppedPickups { get; } = [];

    /// <summary>Persisted systemic conditions on continuous interactables ("area@id") and doors ("door:area@id").</summary>
    public Dictionary<string, Conditions.ConditionSet> Conditions { get; } = new(StringComparer.Ordinal);

    /// <summary>Authored interactables whose initial conditions have already been seeded (persisted so expiry or clearing never re-seeds them).</summary>
    public HashSet<string> InitializedConditions { get; } = new(StringComparer.Ordinal);

    /// <summary>Transient manually cycled/pinned focus target ID (not persisted).</summary>
    public string? PinnedFocusId { get; set; }

    public static string Key(string areaId, string id) => $"{areaId}@{id}";

    public bool IsOpened(string areaId, string id) => Opened.Contains(Key(areaId, id));

    public bool IsUnlocked(string areaId, string id) => Unlocked.Contains(Key(areaId, id));

    public bool IsTrapDisarmed(string areaId, string id) => DisarmedTraps.Contains(Key(areaId, id));

    public bool IsSecretDiscovered(string areaId, string id) => DiscoveredSecrets.Contains(Key(areaId, id));
}

/// <summary>
/// Persists 3D world-space interactable progress in the <c>world_interaction</c> save section.
/// Omitted/empty on grid-only saves so existing saves stay compact.
/// </summary>
public sealed class WorldInteractionSection : StateSection<WorldInteractionState>
{
    private static readonly string[] Fields = ["opened", "unlocked", "disarmed_traps", "discovered_secrets", "dropped_pickups", "conditions", "initialized_conditions"];

    public override string Id => "world_interaction";

    public override int Version => 1;

    public override WorldInteractionState Create() => new();

    public override void Write(Utf8JsonWriter writer, WorldInteractionState state)
    {
        WriteSet(writer, "opened", state.Opened);
        WriteSet(writer, "unlocked", state.Unlocked);
        WriteSet(writer, "disarmed_traps", state.DisarmedTraps);
        WriteSet(writer, "discovered_secrets", state.DiscoveredSecrets);
        WriteSet(writer, "initialized_conditions", state.InitializedConditions);
        if (state.DroppedPickups.Count > 0)
        {
            writer.WriteStartArray("dropped_pickups");
            foreach (DroppedPickup p in state.DroppedPickups)
            {
                writer.WriteStartObject();
                writer.WriteString("id", p.Id);
                writer.WriteString("area", p.AreaId);
                writer.WriteNumber("x", p.X);
                writer.WriteNumber("y", p.Y);
                writer.WriteNumber("z", p.Z);
                writer.WritePropertyName("item");
                CharacterFile.WriteItemCopy(writer, p.Copy);
                writer.WriteString("name", p.Name);
                writer.WriteNumber("radius", p.CollectRadius);
                if (!string.IsNullOrWhiteSpace(p.Owner))
                {
                    writer.WriteString("owner", p.Owner);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        List<KeyValuePair<string, Conditions.ConditionSet>> nonEmptyConditions = state.Conditions
            .Where(e => e.Value.Count > 0)
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .ToList();
        if (nonEmptyConditions.Count > 0)
        {
            writer.WriteStartObject("conditions");
            foreach ((string key, Conditions.ConditionSet set) in nonEmptyConditions)
            {
                writer.WritePropertyName(key);
                writer.WriteStartObject();
                set.WriteFields(writer, omitWhenEmpty: false);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }
    }

    public override WorldInteractionState Read(JsonElement json, StateReadContext context)
    {
        WorldInteractionState state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", "The world_interaction state must be an object.");
            return state;
        }

        foreach (JsonProperty prop in json.EnumerateObject().Where(p => !Fields.Contains(p.Name)))
        {
            context.Dropped($"$.{prop.Name}", $"'{prop.Name}' is not a world_interaction field.");
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        ReadSet(json, "opened", state.Opened, rules, context);
        ReadSet(json, "unlocked", state.Unlocked, rules, context);
        ReadSet(json, "disarmed_traps", state.DisarmedTraps, rules, context);
        ReadSet(json, "discovered_secrets", state.DiscoveredSecrets, rules, context);
        ReadSet(json, "initialized_conditions", state.InitializedConditions, rules, context);
        if (json.TryGetProperty("dropped_pickups", out JsonElement dpEl) && dpEl.ValueKind == JsonValueKind.Array)
        {
            int dpIdx = 0;
            foreach (JsonElement item in dpEl.EnumerateArray())
            {
                string dpPath = $"$.dropped_pickups[{dpIdx}]";
                dpIdx++;
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("id", out JsonElement idEl)
                    && item.TryGetProperty("area", out JsonElement areaEl)
                    && item.TryGetProperty("item", out JsonElement itemEl))
                {
                    ItemCopy? copy = CharacterFile.ReadItemCopy(itemEl, $"{dpPath}.item", rules, context.Dropped, context.Dropped);
                    if (copy is null)
                    {
                        continue;
                    }

                    string? explicitName = item.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                        ? nEl.GetString()
                        : null;
                    string? customName = !string.IsNullOrWhiteSpace(explicitName) && !string.Equals(explicitName, copy.DisplayName, StringComparison.Ordinal)
                        ? explicitName
                        : null;
                    string? owner = item.TryGetProperty("owner", out JsonElement ownEl) && ownEl.ValueKind == JsonValueKind.String
                        ? ownEl.GetString()
                        : null;
                    state.DroppedPickups.Add(new DroppedPickup(
                        idEl.GetString()!,
                        areaEl.GetString()!,
                        item.TryGetProperty("x", out JsonElement xEl) ? xEl.GetDouble() : 0,
                        item.TryGetProperty("y", out JsonElement yEl) ? yEl.GetDouble() : 0,
                        item.TryGetProperty("z", out JsonElement zEl) ? zEl.GetDouble() : 0,
                        copy,
                        customName,
                        item.TryGetProperty("radius", out JsonElement rEl) ? rEl.GetDouble() : 1.2,
                        owner));
                }
            }
        }

        if (json.TryGetProperty("conditions", out JsonElement condsEl) && condsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in condsEl.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                Conditions.ConditionSet set = new();
                set.ReadFields(entry.Value, $"$.conditions.{entry.Name}", rules, context.Dropped, context.Dropped);
                if (set.Count > 0)
                {
                    state.Conditions[entry.Name] = set;
                    state.InitializedConditions.Add(entry.Name);
                }
            }
        }

        return state;
    }

    private static void WriteSet(Utf8JsonWriter writer, string name, HashSet<string> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        writer.WriteStartArray(name);
        foreach (string key in values.Order(StringComparer.Ordinal))
        {
            writer.WriteStringValue(key);
        }

        writer.WriteEndArray();
    }

    private static void ReadSet(JsonElement root, string name, HashSet<string> dest, RuleSet rules, StateReadContext context)
    {
        if (!root.TryGetProperty(name, out JsonElement arr))
        {
            return;
        }

        if (arr.ValueKind != JsonValueKind.Array)
        {
            context.Dropped($"$.{name}", $"{name} must be an array of \"module:area@id\" keys.");
            return;
        }

        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not string key)
            {
                context.Dropped($"$.{name}[{i}]", "Expected string key.");
                i++;
                continue;
            }

            int at = key.IndexOf('@');
            if (at <= 0 || at >= key.Length - 1)
            {
                context.Dropped($"$.{name}[{i}]", $"Invalid world_interaction key '{key}'.");
                i++;
                continue;
            }

            string areaId = key[..at];
            if (rules.Find(DefinitionTypes.Area, areaId, out string? problem) is null)
            {
                context.Dropped($"$.{name}[{i}]", problem!);
                i++;
                continue;
            }

            dest.Add(key);
            i++;
        }
    }
}
