using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>The loot tables and recoverable combat drops a won fight still owes the party, claimed once its scene ends.</summary>
public sealed class PendingLoot
{
    public List<Definition> Tables { get; } = [];

    public List<ItemCopy> Items { get; } = [];
}

/// <summary>
/// Loot: the loot-table type and its checks, rolled over <see cref="Loot"/>,
/// and the tables a fight's victory still owes, in the <c>loot</c> save
/// section.
/// </summary>
public sealed class LootDomain : ITalesDomain
{
    /// <summary>The owed loot tables, saved.</summary>
    public static LootSection Section { get; } = new();

    /// <summary>A loot table: currency and weighted item, sub-table or nothing entries.</summary>
    public static DefinitionType Type { get; } = new(
        "loot-table",
        "A reusable weighted reward table rolling currency expressions and weighted item or nested sub-table drops. Referenced by characters, encounters and treasure events.",
        [
            new("name", new TextKind(), false, "Optional display name."),
            new("currency", new ReferenceKind("currency"), false, "Currency awarded when rolled; required with amount."),
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Currency expression rolled when awarded; required with currency."),
            new("rolls", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "How many weighted picks to roll from entries (defaults to 1 when entries is present)."),
            new("unidentified", new BooleanKind(), false, "If true, dropped items with unknown_name start unidentified unless an entry overrides it."),
            new("entries", new ListKind(new ObjectKind(
            [
                new("weight", new IntegerKind(), false, "Relative weight (positive whole number; defaults to 1)."),
                new("item", new ReferenceKind("item"), false, "An item to award when this entry is rolled."),
                new("count", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "How many copies of item to award (defaults to 1)."),
                new("table", new ReferenceKind("loot-table"), false, "A nested loot-table to roll when this entry is picked (must not form a cycle)."),
                new("nothing", new BooleanKind(), false, "If true, this weighted slot yields no item drop."),
                new("unidentified", new BooleanKind(), false, "Optional per-entry override for whether dropped items start unidentified."),
                new("name", new TextKind(), false, "Optional per-copy custom identified display name override."),
                new("unknown_name", new TextKind(), false, "Optional per-copy unidentified display name override."),
                new("cost", new NumberKind(), false, "Optional per-copy unit cost override (>= 0)."),
                new("item_weight", new NumberKind(), false, "Optional per-copy unit weight override (>= 0)."),
                new("charges", new IntegerKind(), false, "Optional initial charges stamped on dropped copies."),
                new("level", new IntegerKind(), false, "Optional initial level stamped on dropped copies."),
                new("cursed", new BooleanKind(), false, "Optional initial cursed flag stamped on dropped copies."),
                new("spells", new ListKind(new ReferenceKind("spell")), false, "Optional inscribed/device spell list stamped on dropped copies."),
                new("state", new MapKind(new TextKind(), new ExpressionKind(null, Roots.Campaign | Roots.Area)), false, "Optional per-copy item_state overrides evaluated when rolled."),
                new("props", new JsonObjectKind(), false, "Optional arbitrary per-copy scalar properties stamped on dropped copies."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; entry is eligible only while true."),
            ])), false, "Weighted entries picked deterministically per roll. Each entry specifies exactly one of item, table, or nothing: true."),
        ],
        """
        {
          "type": "loot-table",
          "id": "floor1_chest",
          "name": "Floor 1 Chest",
          "currency": "classic:gold",
          "amount": "2d20 * 5",
          "rolls": "1",
          "unidentified": true,
          "entries": [
            { "item": "classic:dagger", "weight": 30 },
            { "item": "classic:long_sword", "weight": 20 },
            { "nothing": true, "weight": 50 }
          ]
        }
        """);

    /// <summary>The treasure event: currency and items found, a loot table rolled, or a fight's owed loot claimed.</summary>
    public static DefinitionType Treasure { get; } = new(
        "treasure",
        "Gives the party currency and items, either explicitly named, rolled from a reusable loot_table, or claimed from deferred post-combat character/encounter loot tables.",
        [
            new("currency", new ReferenceKind("currency"), false, "The currency found. Required with amount; omit both for item-only or loot_table treasure."),
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Currency found, for example \"3d6 * 10\"; shared evenly among the characters, the remainder to the first."),
            new("items", new ListKind(new ReferenceKind("item")), false, "Items found."),
            new("unidentified", new BooleanKind(), false, "If true, found items that declare unknown_name are stowed unidentified."),
            new("loot_table", new ReferenceKind("loot-table"), false, "Optional reusable weighted loot table to roll currency and items from."),
            new("from_combat", new BooleanKind(), false, "If true, rolls and clears any character/encounter loot tables deferred by a preceding combat event with defer_loot: true."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "loot", "kind": "treasure", "currency": "classic:gold", "amount": "2d6 * 10", "items": ["classic:dagger"], "loot_table": "crypt_chest" }""");

    /// <summary><c>{ "op": "roll_loot", "table": "world:chest_loot" }</c>.</summary>
    public static DefinitionType RollLootOp { get; } = new(
        "roll_loot",
        "Rolls a loot-table definition deterministically into the party's pack/purses (default) or into a named destination holder (\"object:<id>\", \"character:<id>\", \"floor:<x>,<y>\", etc.).",
        [
            new("table", new ReferenceKind("loot-table"), true, "The loot-table definition (module:id) to roll."),
            new("to", new TextKind(), false, "Optional destination holder (defaults to the party; supports \"object:<id>\", \"object:<area>@<id>\", \"character:<id>\", \"party:<id>\", \"floor:<x>,<y>\", \"vault\")."),
        ],
        """{ "op": "roll_loot", "table": "world:tier1_hoard" }""");

    public string Id => "loot";

    public string Description => "Loot tables, their checks, and the loot a won fight still owes the party in saves.";

    /// <summary>The owed loot of a running campaign.</summary>
    public static PendingLoot StateOf(DomainState state) => state.Get(Section);

    /// <summary>The owed loot, or null when the module set leaves this domain out.</summary>
    public static PendingLoot? Find(DomainState state) => state.Find(Section);

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Type);
        domain.StateSection(Section);
        domain.SetCheck("loot-table", Check);
        domain.Kind(new DefinitionKind("event", Treasure, RunTreasure));
        domain.SetCheck("event.treasure", CheckTreasure);
        domain.Fact("treasure", "Currency and items the party found or rolled, shared and stowed.");
        domain.ScriptOperation(new ScriptOperation(RollLootOp, ApplyRollLoot));
    }

    private static void ApplyRollLoot(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!json.TryGetProperty("table", out JsonElement tableEl) || tableEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(tableEl.GetString()))
        {
            throw new Kernel.Scripts.ScriptValueException("roll_loot requires \"table\" (loot-table ID).");
        }

        string tableId = tableEl.GetString()!.Trim();
        Definition table = campaign.Rules.Find(Type, tableId, out string? unknown)
            ?? throw new Kernel.Scripts.ScriptValueException($"roll_loot names unknown loot-table \"{tableId}\" ({unknown}).");
        string? to = json.TryGetProperty("to", out JsonElement toEl) && toEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(toEl.GetString())
            ? toEl.GetString()!.Trim()
            : null;
        campaign.Runner.Loot.RollLootTo(table, to, campaign.Dice, campaign.FactSink);
    }

    private static IDefinition? RunTreasure(DomainContext context, IDefinition evt) =>
        CampaignContext.Of(context).Runner.Loot.Treasure((Definition)evt, context.Dice, CampaignContext.Of(context).FactSink);

    private static void CheckTreasure(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Treasure.Name))
        {
            if (definition.Json.TryGetProperty("currency", out _) != definition.Json.TryGetProperty("amount", out _))
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation("$");
                report(new ModuleDiagnostic("event.treasure", "A treasure event needs both \"currency\" and \"amount\", or neither for item-only treasure.", module, file, jsonPath));
            }
        }
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        void Error(Definition definition, string rule, string path, string message)
        {
            (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
        }

        List<Definition> tables = rules.OfType(Type).ToList();
        foreach (Definition table in tables)
        {
            bool hasCurrency = table.Json.TryGetProperty("currency", out _);
            bool hasAmount = table.Json.TryGetProperty("amount", out _);
            if (hasCurrency != hasAmount)
            {
                Error(table, "loot-table.currency", "$", "A loot-table needs both \"currency\" and \"amount\", or neither.");
            }

            bool hasEntries = table.Json.TryGetProperty("entries", out JsonElement entries) && entries.GetArrayLength() > 0;
            if (table.Json.TryGetProperty("entries", out entries) && entries.GetArrayLength() == 0)
            {
                Error(table, "loot-table.entries", "$.entries", "entries must not be empty; omit entries for a currency-only loot table.");
            }

            if (!hasCurrency && !hasEntries)
            {
                Error(table, "loot-table.empty", "$", "A loot-table needs currency+amount, entries, or both.");
            }

            if (!hasEntries)
            {
                continue;
            }

            for (int index = 0; index < entries.GetArrayLength(); index++)
            {
                JsonElement entry = entries[index];
                string path = $"$.entries[{index}]";
                if (entry.TryGetProperty("weight", out JsonElement weight) && weight.GetInt32() < 1)
                {
                    Error(table, "loot-table.weight", $"{path}.weight", "A loot-table entry weight must be at least 1.");
                }

                bool hasItem = entry.TryGetProperty("item", out _);
                bool hasSubTable = entry.TryGetProperty("table", out _);
                bool hasNothing = entry.TryGetProperty("nothing", out JsonElement nothing) && nothing.GetBoolean();
                int kinds = (hasItem ? 1 : 0) + (hasSubTable ? 1 : 0) + (hasNothing ? 1 : 0);
                if (kinds != 1)
                {
                    Error(table, "loot-table.entry", path, "Each loot-table entry must specify exactly one of \"item\", \"table\", or \"nothing\": true.");
                }
            }
        }

        // Detect cycles across nested loot-table references.
        Dictionary<Definition, int> state = [];
        HashSet<Definition> reported = [];
        foreach (Definition table in tables)
        {
            Visit(table, []);
        }

        void Visit(Definition current, List<Definition> stack)
        {
            if (state.TryGetValue(current, out int mark))
            {
                if (mark == 1 && reported.Add(current))
                {
                    int start = stack.IndexOf(current);
                    string cycle = string.Join(" -> ", stack.Skip(Math.Max(0, start)).Append(current).Select(d => d.QualifiedId));
                    Error(current, "loot-table.cycle", "$.entries", $"Nested loot-table references form a cycle ({cycle}). Break the loop so rolling always terminates.");
                }

                return;
            }

            state[current] = 1;
            stack.Add(current);
            if (current.Json.TryGetProperty("entries", out JsonElement entries))
            {
                for (int index = 0; index < entries.GetArrayLength(); index++)
                {
                    if (rules.References.TryGetValue((current, $"$.entries[{index}].table"), out Definition? subTable))
                    {
                        Visit(subTable, stack);
                    }
                }
            }

            stack.RemoveAt(stack.Count - 1);
            state[current] = 2;
        }
    }
}

/// <summary>
/// <c>{ "pending"?: ["module:table", ...] }</c>: the loot tables a won fight
/// still owes. A table the modules no longer have is dropped with a warning.
/// </summary>
public sealed class LootSection : StateSection<PendingLoot>
{
    public override string Id => "loot";

    public override int Version => 1;

    public override PendingLoot Create() => new();

    public override void Write(Utf8JsonWriter writer, PendingLoot state)
    {
        if (state.Tables.Count > 0)
        {
            writer.WriteStartArray("pending");
            foreach (Definition table in state.Tables)
            {
                writer.WriteStringValue(table.QualifiedId);
            }

            writer.WriteEndArray();
        }

        if (state.Items.Count > 0)
        {
            writer.WriteStartArray("items");
            foreach (ItemCopy copy in state.Items)
            {
                CharacterFile.WriteItemCopy(writer, copy);
            }

            writer.WriteEndArray();
        }
    }

    public override PendingLoot Read(JsonElement json, StateReadContext context)
    {
        PendingLoot state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", "The loot state must be an object { \"pending\"?, \"items\"? }.");
            return state;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => property.Name is not ("pending" or "items")))
        {
            context.Dropped($"$.{property.Name}", $"'{property.Name}' is not a loot field. Fields: pending, items.");
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        if (json.TryGetProperty("pending", out JsonElement pending))
        {
            if (pending.ValueKind != JsonValueKind.Array)
            {
                context.Dropped("$.pending", "pending must be an array of loot-table IDs.");
            }
            else
            {
                int index = 0;
                foreach (JsonElement entry in pending.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String)
                    {
                        context.Dropped($"$.pending[{index}]", "Each pending entry must be a loot-table ID.");
                    }
                    else if (rules.Find(LootDomain.Type, entry.GetString()!, out string? problem) is not Definition table)
                    {
                        context.Dropped($"$.pending[{index}]", problem!);
                    }
                    else
                    {
                        state.Tables.Add(table);
                    }

                    index++;
                }
            }
        }

        if (json.TryGetProperty("items", out JsonElement items))
        {
            if (items.ValueKind != JsonValueKind.Array)
            {
                context.Dropped("$.items", "items must be an array of saved item copies.");
            }
            else
            {
                int index = 0;
                foreach (JsonElement entry in items.EnumerateArray())
                {
                    bool dropped = false;
                    void Drop(string path, string message)
                    {
                        dropped = true;
                        context.Dropped(path, message);
                    }

                    if (CharacterFile.ReadItemCopy(entry, $"$.items[{index}]", rules, Drop, Drop) is ItemCopy copy && !dropped)
                    {
                        state.Items.Add(copy);
                    }

                    index++;
                }
            }
        }

        return state;
    }
}
