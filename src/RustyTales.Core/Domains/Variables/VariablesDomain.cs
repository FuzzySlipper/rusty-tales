using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>The values of a campaign's scalar variables, keyed numeric maps, and bitsets.</summary>
public sealed class VariableValues
{
    public Dictionary<string, Value> Campaign { get; } = [];

    /// <summary>Values of area-scoped variables, keyed by each area's qualified ID.</summary>
    public Dictionary<string, Dictionary<string, Value>> Areas { get; } = [];

    /// <summary>Campaign-scoped persistent keyed numeric maps: map name -&gt; sorted string key -&gt; signed decimal.</summary>
    public Dictionary<string, SortedDictionary<string, decimal>> CampaignMaps { get; } = new(StringComparer.Ordinal);

    /// <summary>Area-scoped persistent keyed numeric maps: area qualified ID -&gt; map name -&gt; sorted key -&gt; signed decimal.</summary>
    public Dictionary<string, Dictionary<string, SortedDictionary<string, decimal>>> AreaMaps { get; } = new(StringComparer.Ordinal);

    /// <summary>Faction-scoped persistent keyed numeric maps: faction ID -&gt; map name -&gt; sorted key -&gt; signed decimal.</summary>
    public Dictionary<string, Dictionary<string, SortedDictionary<string, decimal>>> FactionMaps { get; } = new(StringComparer.Ordinal);

    /// <summary>Campaign-scoped persistent integer-indexed bitsets: bitset name -&gt; sorted non-negative bit indices.</summary>
    public Dictionary<string, SortedSet<int>> CampaignBitsets { get; } = new(StringComparer.Ordinal);

    /// <summary>Area-scoped persistent integer-indexed bitsets: area qualified ID -&gt; bitset name -&gt; sorted bit indices.</summary>
    public Dictionary<string, Dictionary<string, SortedSet<int>>> AreaBitsets { get; } = new(StringComparer.Ordinal);

    /// <summary>Faction-scoped persistent integer-indexed bitsets: faction ID -&gt; bitset name -&gt; sorted bit indices.</summary>
    public Dictionary<string, Dictionary<string, SortedSet<int>>> FactionBitsets { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Campaign and area variables plus scoped persistent keyed numeric maps and integer-indexed bitsets,
/// saved in the <c>variables</c> section. Their values are read by expressions anywhere (conditions,
/// cell and object <c>when</c>, shops, triggers' <c>set</c>, scripts), not only by events.
/// </summary>
public sealed class VariablesDomain : ITalesDomain
{
    private static readonly VariablesSection Section = new();

    public static ScriptRecord KeyedMapEntry { get; } = new(
        "KeyedMapEntry",
        "One deterministic key-value entry from a persistent keyed numeric map.",
        [
            new("key", ExprType.Text, "The normalized string key (integer keys are formatted canonically, e.g. \"42\")."),
            new("value", ExprType.Number, "The signed numeric value."),
        ]);

    private static readonly DefinitionType MapSetOp = new(
        "map_set",
        "Sets a signed numeric entry in a persistent keyed map. " + KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, KeyedState.ScopeDocumentation),
            new("map", new TextKind(), true, "Logical map name (for example \"affinity\", \"attitude\", \"slots\")."),
            new("key", new ScalarKind(), true, "String or integer key."),
            new("value", new NumberKind(), true, "Signed numeric value to store."),
        ],
        """{ "op": "map_set", "scope": "faction:umpani", "map": "attitude", "key": "t_rang", "value": -25 }""");

    private static readonly DefinitionType MapAddOp = new(
        "map_add",
        "Adds a signed delta to a key in a persistent keyed map (starting from 0 if unset). " + KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, KeyedState.ScopeDocumentation),
            new("map", new TextKind(), true, "Logical map name."),
            new("key", new ScalarKind(), true, "String or integer key."),
            new("amount", new NumberKind(), true, "Signed numeric delta to add."),
        ],
        """{ "op": "map_add", "scope": "character:hero", "map": "npc_affinity", "key": 12, "amount": 5 }""");

    private static readonly DefinitionType MapRemoveOp = new(
        "map_remove",
        "Removes a key from a persistent keyed map. " + KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, KeyedState.ScopeDocumentation),
            new("map", new TextKind(), true, "Logical map name."),
            new("key", new ScalarKind(), true, "String or integer key to remove."),
        ],
        """{ "op": "map_remove", "scope": "campaign", "map": "quest_maps", "key": 3 }""");

    private static readonly DefinitionType MapClearOp = new(
        "map_clear",
        "Clears all entries from a persistent keyed map. " + KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, KeyedState.ScopeDocumentation),
            new("map", new TextKind(), true, "Logical map name to clear."),
        ],
        """{ "op": "map_clear", "scope": "area", "map": "room_counts" }""");

    private static readonly DefinitionType BitSetOp = new(
        "bit_set",
        "Sets (or clears when value is false) an integer bit index (>= 0) in a persistent bitset. " + KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, KeyedState.ScopeDocumentation),
            new("bitset", new TextKind(), true, "Logical bitset name (for example \"level_flags\", \"known_spells\")."),
            new("index", new IntegerKind(), true, "Non-negative integer bit index."),
            new("value", new BooleanKind(), false, "Bit state to write (default true; pass false to clear)."),
        ],
        """{ "op": "bit_set", "scope": "area", "bitset": "level_flags", "index": 14, "value": true }""");

    private static readonly DefinitionType BitClearOp = new(
        "bit_clear",
        "Clears an integer bit index (>= 0) in a persistent bitset. " + KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, KeyedState.ScopeDocumentation),
            new("bitset", new TextKind(), true, "Logical bitset name."),
            new("index", new IntegerKind(), true, "Non-negative integer bit index to clear."),
        ],
        """{ "op": "bit_clear", "scope": "campaign", "bitset": "world_flags", "index": 7 }""");

    private static readonly DefinitionType BitToggleOp = new(
        "bit_toggle",
        "Toggles an integer bit index (>= 0) in a persistent bitset. " + KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, KeyedState.ScopeDocumentation),
            new("bitset", new TextKind(), true, "Logical bitset name."),
            new("index", new IntegerKind(), true, "Non-negative integer bit index to toggle."),
        ],
        """{ "op": "bit_toggle", "scope": "character:hero", "bitset": "action_bits", "index": 3 }""");

    private static readonly DefinitionType BitClearAllOp = new(
        "bit_clear_all",
        "Clears every set bit in a persistent bitset. " + KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, KeyedState.ScopeDocumentation),
            new("bitset", new TextKind(), true, "Logical bitset name to clear."),
        ],
        """{ "op": "bit_clear_all", "scope": "area", "bitset": "cell_bits" }""");

    public string Id => "variables";

    public string Description => "Campaign and area variables plus persistent scoped keyed numeric maps and integer-indexed bitsets, readable from expressions and scripts.";

    /// <summary>The variable values in <paramref name="state"/>, or null when the module set leaves this domain out.</summary>
    public static VariableValues? Find(DomainState state) => state.Find(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);

        domain.ScriptOperation(new ScriptOperation(MapSetOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string? scope = ReadOptionalString(json, "scope");
            string map = ReadRequiredString(json, "map", "map_set");
            string key = ReadRequiredKey(json, "key", "map_set");
            decimal value = ReadRequiredDecimal(json, "value", "map_set");
            KeyedState.SetMapValue(campaign.Rules, campaign.Campaign, scope, map, key, value);
        }));

        domain.ScriptOperation(new ScriptOperation(MapAddOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string? scope = ReadOptionalString(json, "scope");
            string map = ReadRequiredString(json, "map", "map_add");
            string key = ReadRequiredKey(json, "key", "map_add");
            decimal amount = ReadRequiredDecimal(json, "amount", "map_add");
            KeyedState.AddMapValue(campaign.Rules, campaign.Campaign, scope, map, key, amount);
        }));

        domain.ScriptOperation(new ScriptOperation(MapRemoveOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string? scope = ReadOptionalString(json, "scope");
            string map = ReadRequiredString(json, "map", "map_remove");
            string key = ReadRequiredKey(json, "key", "map_remove");
            KeyedState.RemoveMapKey(campaign.Rules, campaign.Campaign, scope, map, key);
        }));

        domain.ScriptOperation(new ScriptOperation(MapClearOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string? scope = ReadOptionalString(json, "scope");
            string map = ReadRequiredString(json, "map", "map_clear");
            KeyedState.ClearMap(campaign.Rules, campaign.Campaign, scope, map);
        }));

        domain.ScriptOperation(new ScriptOperation(BitSetOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string? scope = ReadOptionalString(json, "scope");
            string bitset = ReadRequiredString(json, "bitset", "bit_set");
            int index = ReadRequiredBitIndex(json, "index", "bit_set");
            bool value = !json.TryGetProperty("value", out JsonElement vEl) || vEl.ValueKind != JsonValueKind.False;
            KeyedState.SetBit(campaign.Rules, campaign.Campaign, scope, bitset, index, value);
        }));

        domain.ScriptOperation(new ScriptOperation(BitClearOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string? scope = ReadOptionalString(json, "scope");
            string bitset = ReadRequiredString(json, "bitset", "bit_clear");
            int index = ReadRequiredBitIndex(json, "index", "bit_clear");
            KeyedState.ClearBit(campaign.Rules, campaign.Campaign, scope, bitset, index);
        }));

        domain.ScriptOperation(new ScriptOperation(BitToggleOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string? scope = ReadOptionalString(json, "scope");
            string bitset = ReadRequiredString(json, "bitset", "bit_toggle");
            int index = ReadRequiredBitIndex(json, "index", "bit_toggle");
            KeyedState.ToggleBit(campaign.Rules, campaign.Campaign, scope, bitset, index);
        }));

        domain.ScriptOperation(new ScriptOperation(BitClearAllOp, (context, json) =>
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string? scope = ReadOptionalString(json, "scope");
            string bitset = ReadRequiredString(json, "bitset", "bit_clear_all");
            KeyedState.ClearBitset(campaign.Rules, campaign.Campaign, scope, bitset);
        }));

        domain.ScriptQuery(new ScriptQuery(
            "map_get",
            "Reads a signed numeric value from a persistent keyed map (returning default_value or 0 when unset). Accepts string, integer/numeric, or boolean keys. " + KeyedState.ScopeDocumentation,
            [("scope", ExprType.Text), ("map", ExprType.Text), ("key", ExprType.Text), ("default_value", ExprType.Number)],
            new ScriptField("value", ExprType.Number, "Signed numeric map value or default."),
            (context, args) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                string scope = args[0].Text;
                string map = args[1].Text;
                string key = KeyedState.NormalizeKey(args[2]);
                decimal defVal = args.Count > 3 && args[3].Type == ExprType.Number ? args[3].Number : 0m;
                return ScriptArg.Of(KeyedState.GetMapValue(campaign.Rules, campaign.Campaign, scope, map, key, defVal));
            },
            OptionalCount: 1,
            AnyScalarParameters: new HashSet<int> { 2 }));

        domain.ScriptQuery(new ScriptQuery(
            "map_entries",
            "Returns every entry in a persistent keyed map in deterministic ordinal key order. " + KeyedState.ScopeDocumentation,
            [("scope", ExprType.Text), ("map", ExprType.Text)],
            ScriptField.RecordOf("entries", KeyedMapEntry, "Sorted key-value entries in the map.", list: true),
            (context, args) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                IReadOnlyList<(string Key, decimal Value)> entries = KeyedState.GetMapEntries(campaign.Rules, campaign.Campaign, args[0].Text, args[1].Text);
                return ScriptArg.Records(entries.Select(e => (IReadOnlyList<(string, ScriptArg)>)[
                    ("key", ScriptArg.Of(e.Key)),
                    ("value", ScriptArg.Of(e.Value)),
                ]));
            }));

        domain.ScriptQuery(new ScriptQuery(
            "bit_test",
            "Returns true if bit index (>= 0) is set in a persistent bitset. " + KeyedState.ScopeDocumentation,
            [("scope", ExprType.Text), ("bitset", ExprType.Text), ("index", ExprType.Number)],
            new ScriptField("set", ExprType.Boolean, "True when the bit is set."),
            (context, args) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                return ScriptArg.Of(KeyedState.TestBit(campaign.Rules, campaign.Campaign, args[0].Text, args[1].Text, (int)decimal.Truncate(args[2].Number)));
            }));

        domain.ScriptQuery(new ScriptQuery(
            "bit_count",
            "Returns the number of set bits in a persistent bitset. " + KeyedState.ScopeDocumentation,
            [("scope", ExprType.Text), ("bitset", ExprType.Text)],
            new ScriptField("count", ExprType.Number, "Number of set bits."),
            (context, args) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                return ScriptArg.Of(KeyedState.CountBits(campaign.Rules, campaign.Campaign, args[0].Text, args[1].Text));
            }));

        domain.ScriptQuery(new ScriptQuery(
            "bit_first",
            "Returns the lowest set bit index in a persistent bitset, or -1 if no bit is set. " + KeyedState.ScopeDocumentation,
            [("scope", ExprType.Text), ("bitset", ExprType.Text)],
            new ScriptField("index", ExprType.Number, "Lowest set bit index, or -1 when empty."),
            (context, args) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                return ScriptArg.Of(KeyedState.FirstSetBit(campaign.Rules, campaign.Campaign, args[0].Text, args[1].Text));
            }));

        domain.ScriptQuery(new ScriptQuery(
            "bit_list",
            "Returns all set bit indices in a persistent bitset in ascending integer order. " + KeyedState.ScopeDocumentation,
            [("scope", ExprType.Text), ("bitset", ExprType.Text)],
            new ScriptField("indices", ExprType.Number, "Ascending set bit indices.", List: true),
            (context, args) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                IReadOnlyList<int> bits = KeyedState.ListBits(campaign.Rules, campaign.Campaign, args[0].Text, args[1].Text);
                return ScriptArg.List(bits.Select(b => (decimal)b));
            }));
    }

    private static string? ReadOptionalString(JsonElement json, string prop) =>
        json.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string ReadRequiredString(JsonElement json, string prop, string opName) =>
        json.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!
            : throw new ScriptValueException($"{opName} requires non-empty '{prop}'.");

    private static string ReadRequiredKey(JsonElement json, string prop, string opName)
    {
        if (!json.TryGetProperty(prop, out JsonElement el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array)
        {
            throw new ScriptValueException($"{opName} requires scalar '{prop}' (string or number).");
        }

        return KeyedState.NormalizeJsonKey(el);
    }

    private static decimal ReadRequiredDecimal(JsonElement json, string prop, string opName) =>
        json.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out decimal val)
            ? val
            : throw new ScriptValueException($"{opName} requires numeric '{prop}'.");

    private static int ReadRequiredBitIndex(JsonElement json, string prop, string opName)
    {
        if (!json.TryGetProperty(prop, out JsonElement el) || el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int idx) || idx < 0)
        {
            throw new ScriptValueException($"{opName} requires non-negative integer '{prop}'.");
        }

        return idx;
    }

    /// <summary>
    /// A campaign variable's starting value drawn from its pick list by weight,
    /// keyed by the variable so it is the same for a seed whatever else draws.
    /// </summary>
    internal static Value Picked(RuleSet rules, Definition variable, ulong seed, Evaluator evaluator)
    {
        JsonElement options = variable.Json.GetProperty("pick");
        List<int> weights = options.EnumerateArray().Select(option => option.TryGetProperty("weight", out JsonElement weight) ? weight.GetInt32() : 1).ToList();
        uint draw = DeterministicRandom.Shared.DrawKeyed(seed, DefinitionTypes.VariablePickScope, variable.QualifiedId, (uint)weights.Sum());
        int index = 0;
        while (draw >= weights[index])
        {
            draw -= (uint)weights[index];
            index++;
        }

        string path = $"$.pick[{index}].value";
        return CampaignRunner.Located(variable, path, () => evaluator.Evaluate(rules.Expression(variable, path), null, null));
    }

    /// <summary>
    /// The <c>variables</c> section: <c>{ "campaign": { id: value }, "areas": { area: { id: value } }, ... }</c>.
    /// Optional keyed maps and bitsets (<c>campaign_maps</c>, <c>area_maps</c>, <c>faction_maps</c>,
    /// <c>campaign_bitsets</c>, <c>area_bitsets</c>, <c>faction_bitsets</c>) are omitted when empty for full save compatibility.
    /// </summary>
    private sealed class VariablesSection : StateSection<VariableValues>
    {
        private static readonly string[] Fields =
        [
            "campaign", "areas",
            "campaign_maps", "area_maps", "faction_maps",
            "campaign_bitsets", "area_bitsets", "faction_bitsets",
        ];

        public override string Id => "variables";

        public override int Version => 1;

        public override VariableValues Create() => new();

        public override void Write(Utf8JsonWriter writer, VariableValues state)
        {
            writer.WriteStartObject("campaign");
            foreach ((string id, Value value) in state.Campaign.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                WriteValue(writer, id, value);
            }

            writer.WriteEndObject();
            writer.WriteStartObject("areas");
            foreach ((string area, Dictionary<string, Value> values) in state.Areas.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(area);
                foreach ((string id, Value value) in values.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    WriteValue(writer, id, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();

            WriteFlatMaps(writer, "campaign_maps", state.CampaignMaps);
            WriteScopedMaps(writer, "area_maps", state.AreaMaps);
            WriteScopedMaps(writer, "faction_maps", state.FactionMaps);
            WriteFlatBitsets(writer, "campaign_bitsets", state.CampaignBitsets);
            WriteScopedBitsets(writer, "area_bitsets", state.AreaBitsets);
            WriteScopedBitsets(writer, "faction_bitsets", state.FactionBitsets);
        }

        public override VariableValues Read(JsonElement json, StateReadContext context)
        {
            VariableValues state = new();
            if (json.ValueKind != JsonValueKind.Object)
            {
                context.Error("$", "The variables state must be an object { \"campaign\", \"areas\" }.");
                return state;
            }

            foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
            {
                context.Error($"$.{property.Name}", $"'{property.Name}' is not a variables field. Fields: {string.Join(", ", Fields)}.");
            }

            RuleSet rules = CampaignContext.RulesOf(context.Definitions);
            if (!json.TryGetProperty("campaign", out JsonElement campaign) || campaign.ValueKind != JsonValueKind.Object)
            {
                context.Error("$.campaign", "campaign must be an object containing the campaign-scoped variable values.");
            }
            else
            {
                ReadValues(campaign, "$.campaign", rules.Variables, state.Campaign, "campaign", context);
            }

            if (!json.TryGetProperty("areas", out JsonElement areas) || areas.ValueKind != JsonValueKind.Object)
            {
                context.Error("$.areas", "areas must be an object mapping each area ID to its area-scoped variable values.");
                return state;
            }

            foreach (Definition area in rules.OfType(DefinitionTypes.Area))
            {
                if (!areas.TryGetProperty(area.QualifiedId, out JsonElement values) || values.ValueKind != JsonValueKind.Object)
                {
                    context.Error($"$.areas.{area.QualifiedId}", $"Missing values for area {area.QualifiedId}.");
                    continue;
                }

                Dictionary<string, Value> destination = [];
                state.Areas[area.QualifiedId] = destination;
                ReadValues(values, $"$.areas.{area.QualifiedId}", rules.AreaVariables, destination, "area", context);
            }

            foreach (JsonProperty extra in areas.EnumerateObject().Where(property => rules.OfType(DefinitionTypes.Area).All(area => area.QualifiedId != property.Name)))
            {
                context.Error($"$.areas.{extra.Name}", $"'{extra.Name}' is not an area of this module set.");
            }

            ReadFlatMaps(json, "campaign_maps", state.CampaignMaps, context);
            ReadScopedMaps(json, "area_maps", state.AreaMaps, context);
            ReadScopedMaps(json, "faction_maps", state.FactionMaps, context);
            ReadFlatBitsets(json, "campaign_bitsets", state.CampaignBitsets, context);
            ReadScopedBitsets(json, "area_bitsets", state.AreaBitsets, context);
            ReadScopedBitsets(json, "faction_bitsets", state.FactionBitsets, context);

            return state;
        }

        private static void WriteFlatMaps(Utf8JsonWriter writer, string propertyName, Dictionary<string, SortedDictionary<string, decimal>> maps)
        {
            List<KeyValuePair<string, SortedDictionary<string, decimal>>> nonEmpty = maps
                .Where(e => e.Value.Count > 0)
                .OrderBy(e => e.Key, StringComparer.Ordinal)
                .ToList();
            if (nonEmpty.Count == 0)
            {
                return;
            }

            writer.WriteStartObject(propertyName);
            foreach ((string mapName, SortedDictionary<string, decimal> entries) in nonEmpty)
            {
                writer.WriteStartObject(mapName);
                foreach ((string k, decimal v) in entries)
                {
                    writer.WriteNumber(k, v);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        private static void WriteScopedMaps(Utf8JsonWriter writer, string propertyName, Dictionary<string, Dictionary<string, SortedDictionary<string, decimal>>> scoped)
        {
            List<(string ScopeId, List<KeyValuePair<string, SortedDictionary<string, decimal>>> Maps)> nonEmpty = scoped
                .Select(s => (s.Key, s.Value.Where(m => m.Value.Count > 0).OrderBy(m => m.Key, StringComparer.Ordinal).ToList()))
                .Where(x => x.Item2.Count > 0)
                .OrderBy(x => x.Key, StringComparer.Ordinal)
                .ToList();
            if (nonEmpty.Count == 0)
            {
                return;
            }

            writer.WriteStartObject(propertyName);
            foreach ((string scopeId, List<KeyValuePair<string, SortedDictionary<string, decimal>>> maps) in nonEmpty)
            {
                writer.WriteStartObject(scopeId);
                foreach ((string mapName, SortedDictionary<string, decimal> entries) in maps)
                {
                    writer.WriteStartObject(mapName);
                    foreach ((string k, decimal v) in entries)
                    {
                        writer.WriteNumber(k, v);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        private static void WriteFlatBitsets(Utf8JsonWriter writer, string propertyName, Dictionary<string, SortedSet<int>> bitsets)
        {
            List<KeyValuePair<string, SortedSet<int>>> nonEmpty = bitsets
                .Where(e => e.Value.Count > 0)
                .OrderBy(e => e.Key, StringComparer.Ordinal)
                .ToList();
            if (nonEmpty.Count == 0)
            {
                return;
            }

            writer.WriteStartObject(propertyName);
            foreach ((string name, SortedSet<int> bits) in nonEmpty)
            {
                writer.WriteStartArray(name);
                foreach (int bit in bits)
                {
                    writer.WriteNumberValue(bit);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        private static void WriteScopedBitsets(Utf8JsonWriter writer, string propertyName, Dictionary<string, Dictionary<string, SortedSet<int>>> scoped)
        {
            List<(string ScopeId, List<KeyValuePair<string, SortedSet<int>>> Bitsets)> nonEmpty = scoped
                .Select(s => (s.Key, s.Value.Where(b => b.Value.Count > 0).OrderBy(b => b.Key, StringComparer.Ordinal).ToList()))
                .Where(x => x.Item2.Count > 0)
                .OrderBy(x => x.Key, StringComparer.Ordinal)
                .ToList();
            if (nonEmpty.Count == 0)
            {
                return;
            }

            writer.WriteStartObject(propertyName);
            foreach ((string scopeId, List<KeyValuePair<string, SortedSet<int>>> bitsets) in nonEmpty)
            {
                writer.WriteStartObject(scopeId);
                foreach ((string name, SortedSet<int> bits) in bitsets)
                {
                    writer.WriteStartArray(name);
                    foreach (int bit in bits)
                    {
                        writer.WriteNumberValue(bit);
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        private static void ReadFlatMaps(JsonElement root, string propertyName, Dictionary<string, SortedDictionary<string, decimal>> dest, StateReadContext context)
        {
            if (!root.TryGetProperty(propertyName, out JsonElement el))
            {
                return;
            }

            if (el.ValueKind != JsonValueKind.Object)
            {
                context.Error($"$.{propertyName}", $"{propertyName} must be an object mapping map names to numeric dictionaries.");
                return;
            }

            ReadMapObject(el, $"$.{propertyName}", dest, context);
        }

        private static void ReadScopedMaps(JsonElement root, string propertyName, Dictionary<string, Dictionary<string, SortedDictionary<string, decimal>>> dest, StateReadContext context)
        {
            if (!root.TryGetProperty(propertyName, out JsonElement el))
            {
                return;
            }

            if (el.ValueKind != JsonValueKind.Object)
            {
                context.Error($"$.{propertyName}", $"{propertyName} must be an object keyed by scope ID.");
                return;
            }

            foreach (JsonProperty scopeProp in el.EnumerateObject())
            {
                if (scopeProp.Value.ValueKind != JsonValueKind.Object)
                {
                    context.Error($"$.{propertyName}.{scopeProp.Name}", "Scoped maps entry must be an object.");
                    continue;
                }

                Dictionary<string, SortedDictionary<string, decimal>> inner = new(StringComparer.Ordinal);
                ReadMapObject(scopeProp.Value, $"$.{propertyName}.{scopeProp.Name}", inner, context);
                if (inner.Count > 0)
                {
                    dest[scopeProp.Name] = inner;
                }
            }
        }

        private static void ReadMapObject(JsonElement el, string at, Dictionary<string, SortedDictionary<string, decimal>> dest, StateReadContext context)
        {
            foreach (JsonProperty mapProp in el.EnumerateObject())
            {
                if (mapProp.Value.ValueKind != JsonValueKind.Object)
                {
                    context.Error($"{at}.{mapProp.Name}", "Each keyed map must be an object of numeric values.");
                    continue;
                }

                SortedDictionary<string, decimal> map = new(StringComparer.Ordinal);
                foreach (JsonProperty kv in mapProp.Value.EnumerateObject())
                {
                    if (kv.Value.ValueKind != JsonValueKind.Number || !kv.Value.TryGetDecimal(out decimal num))
                    {
                        context.Error($"{at}.{mapProp.Name}.{kv.Name}", "Keyed map values must be numbers.");
                        continue;
                    }

                    map[kv.Name] = num;
                }

                if (map.Count > 0)
                {
                    dest[mapProp.Name] = map;
                }
            }
        }

        private static void ReadFlatBitsets(JsonElement root, string propertyName, Dictionary<string, SortedSet<int>> dest, StateReadContext context)
        {
            if (!root.TryGetProperty(propertyName, out JsonElement el))
            {
                return;
            }

            if (el.ValueKind != JsonValueKind.Object)
            {
                context.Error($"$.{propertyName}", $"{propertyName} must be an object mapping bitset names to integer arrays.");
                return;
            }

            ReadBitsetObject(el, $"$.{propertyName}", dest, context);
        }

        private static void ReadScopedBitsets(JsonElement root, string propertyName, Dictionary<string, Dictionary<string, SortedSet<int>>> dest, StateReadContext context)
        {
            if (!root.TryGetProperty(propertyName, out JsonElement el))
            {
                return;
            }

            if (el.ValueKind != JsonValueKind.Object)
            {
                context.Error($"$.{propertyName}", $"{propertyName} must be an object keyed by scope ID.");
                return;
            }

            foreach (JsonProperty scopeProp in el.EnumerateObject())
            {
                if (scopeProp.Value.ValueKind != JsonValueKind.Object)
                {
                    context.Error($"$.{propertyName}.{scopeProp.Name}", "Scoped bitsets entry must be an object.");
                    continue;
                }

                Dictionary<string, SortedSet<int>> inner = new(StringComparer.Ordinal);
                ReadBitsetObject(scopeProp.Value, $"$.{propertyName}.{scopeProp.Name}", inner, context);
                if (inner.Count > 0)
                {
                    dest[scopeProp.Name] = inner;
                }
            }
        }

        private static void ReadBitsetObject(JsonElement el, string at, Dictionary<string, SortedSet<int>> dest, StateReadContext context)
        {
            foreach (JsonProperty bitProp in el.EnumerateObject())
            {
                if (bitProp.Value.ValueKind != JsonValueKind.Array)
                {
                    context.Error($"{at}.{bitProp.Name}", "Each bitset must be an array of non-negative integers.");
                    continue;
                }

                SortedSet<int> bits = [];
                int bi = 0;
                foreach (JsonElement bitEl in bitProp.Value.EnumerateArray())
                {
                    if (bitEl.ValueKind != JsonValueKind.Number || !bitEl.TryGetInt32(out int bitIdx) || bitIdx < 0)
                    {
                        context.Error($"{at}.{bitProp.Name}[{bi}]", "Bitset indices must be non-negative integers.");
                    }
                    else
                    {
                        bits.Add(bitIdx);
                    }

                    bi++;
                }

                if (bits.Count > 0)
                {
                    dest[bitProp.Name] = bits;
                }
            }
        }

        private static void ReadValues(JsonElement values, string at, Dictionary<string, Definition> definitions, Dictionary<string, Value> destination, string scope, StateReadContext context)
        {
            foreach (Definition variable in definitions.Values)
            {
                if (!values.TryGetProperty(variable.Id, out JsonElement value))
                {
                    context.Error(at, $"Missing {scope} variable {variable.Id}.");
                    continue;
                }

                string type = variable.Json.GetProperty("value_type").GetString()!;
                Value? read = (type, value.ValueKind) switch
                {
                    ("number", JsonValueKind.Number) when value.TryGetDecimal(out decimal number) => Value.Of(number),
                    ("boolean", JsonValueKind.True or JsonValueKind.False) => Value.Of(value.GetBoolean()),
                    ("text", JsonValueKind.String) => Value.Of(value.GetString()!),
                    _ => null,
                };
                if (read is null)
                {
                    context.Error($"{at}.{variable.Id}", $"{variable.Id} is a {type} variable, but the saved value is {JsonFiles.Describe(value.ValueKind)}.");
                }
                else
                {
                    destination[variable.Id] = read.Value;
                }
            }

            foreach (JsonProperty extra in values.EnumerateObject().Where(property => !definitions.ContainsKey(property.Name)))
            {
                context.Error($"{at}.{extra.Name}", $"'{extra.Name}' is not a {scope} variable of this module set.");
            }
        }

        private static void WriteValue(Utf8JsonWriter writer, string id, Value value)
        {
            switch (value.Type)
            {
                case ExprType.Number:
                    writer.WriteNumber(id, value.Number);
                    break;
                case ExprType.Boolean:
                    writer.WriteBoolean(id, value.Boolean);
                    break;
                default:
                    writer.WriteString(id, value.Text);
                    break;
            }
        }
    }
}
