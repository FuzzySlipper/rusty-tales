using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>The party's shared pack and any runtime capacity expansion.</summary>
public sealed class PartyPack
{
    public Pack Pack { get; } = new();

    /// <summary>Optional runtime override for pack space capacity (persisted in saves).</summary>
    public int? SpacesOverride { get; set; }
}

/// <summary>
/// The party's shared pack: its save section, the give and take event kinds,
/// and the checks on a campaign's <c>inventory</c> and on item counts. A
/// character's own pack and equipment are saved with the character.
/// </summary>
public sealed class PackDomain : ITalesDomain
{
    /// <summary>The shared pack, saved.</summary>
    public static PackSection Section { get; } = new();

    /// <summary>The give event kind.</summary>
    public static DefinitionType Give { get; } = new(
        "give",
        "Gives copies of an item to the party's carried inventory.",
        [
            new("item", new ReferenceKind("item"), true, "The item."),
            new("count", new IntegerKind(), false, "How many copies, a positive whole number; defaults to 1."),
            new("unidentified", new BooleanKind(), false, "If true, given copies of an item with unknown_name start unidentified."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "supplies", "kind": "give", "item": "classic:dagger", "count": 2, "next": "gate" }""");

    /// <summary>The take event kind.</summary>
    public static DefinitionType Take { get; } = new(
        "take",
        "Takes copies of an item, from carried inventory first, then party members' equipment. If there aren't enough, takes nothing and follows on_refused.",
        [
            new("item", new ReferenceKind("item"), true, "The item."),
            new("count", new IntegerKind(), false, "How many copies, a positive whole number; defaults to 1."),
            EventTypes.Next,
            new("on_refused", new ReferenceKind("event"), false, "The event when the party lacks the full count; without it, the chain ends."),
        ],
        """{ "type": "event", "id": "pay_toll", "kind": "take", "item": "classic:dagger", "next": "through", "on_refused": "gate" }""");

    /// <summary><c>{ "op": "set_pack_capacity", "delta": 6, "max": 36 }</c>.</summary>
    public static DefinitionType SetPackCapacityOp { get; } = new(
        "set_pack_capacity",
        "Sets or adjusts the live pack grid capacity (spaces), persisted across saves and reflected immediately in pack commands and UI projections.",
        [
            new("spaces", new IntegerKind(), false, "Explicit new pack space count (>= 1). Mutually exclusive with delta."),
            new("delta", new IntegerKind(), false, "Signed adjustment added to current pack spaces (clamped to >= 1 and optional max)."),
            new("max", new IntegerKind(), false, "Optional upper bound when applying delta (or spaces)."),
        ],
        """{ "op": "set_pack_capacity", "delta": 6, "max": 36 }""");

    public string Id => "pack";

    public string Description => "The party's shared pack in saves, the give and take event kinds, and the checks on a campaign's pack and on item counts.";

    /// <summary>The shared pack of a running campaign.</summary>
    public static PartyPack StateOf(DomainState state) => state.Get(Section);

    /// <summary>The shared pack, or null when the module set leaves this domain out and members carry their own.</summary>
    public static PartyPack? Find(DomainState state) => state.Find(Section);

    public void Register(DomainRegistration domain)
    {
        domain.TargetProvider(new Systemic.PackItemTargetProvider());
        domain.Kind(new DefinitionKind("event", Give, ChangeItems));
        domain.Kind(new DefinitionKind("event", Take, ChangeItems));
        domain.StateSection(Section);
        domain.ScriptOperation(new ScriptOperation(SetPackCapacityOp, ApplySetPackCapacity));
        domain.SetCheck("campaign.inventory", Check);
        domain.Fact("give", "Copies of an item given to the party.");
        domain.Fact("take", "Copies of an item taken from the party.");
    }

    private static IDefinition? ChangeItems(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Items.ChangeItems((Definition)evt, campaign.FactSink);
    }

    private static void ApplySetPackCapacity(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        PartyPack partyPack = StateOf(campaign.State);
        int current = campaign.Runner.Packs.Spaces;
        int explicitSpaces = 0;
        int delta = 0;
        bool hasSpaces = json.TryGetProperty("spaces", out JsonElement spacesEl) && spacesEl.TryGetInt32(out explicitSpaces);
        bool hasDelta = json.TryGetProperty("delta", out JsonElement deltaEl) && deltaEl.TryGetInt32(out delta);
        if (!hasSpaces && !hasDelta)
        {
            throw new Kernel.Scripts.ScriptValueException("set_pack_capacity requires either \"spaces\" or \"delta\"");
        }

        int next = hasSpaces ? explicitSpaces : current + delta;
        if (json.TryGetProperty("max", out JsonElement maxEl) && maxEl.TryGetInt32(out int maxSpaces) && maxSpaces >= 1)
        {
            next = Math.Min(next, maxSpaces);
        }

        if (next < 1)
        {
            next = 1;
        }

        partyPack.SpacesOverride = next;
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        void Error(Definition definition, string rule, string path, string message)
        {
            (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
        }

        foreach (Definition campaign in rules.OfType(DefinitionTypes.Campaign))
        {
            CheckInventory(campaign);
        }

        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() is "give" or "take"))
        {
            if (definition.Json.TryGetProperty("count", out JsonElement copies) && copies.GetInt32() <= 0)
            {
                Error(definition, "event.items", "$.count", "An item count must be a positive whole number; omit count for one copy.");
            }
        }

        foreach (Definition item in rules.OfType(DefinitionTypes.Item))
        {
            if (!item.Json.TryGetProperty("container", out JsonElement container))
            {
                continue;
            }

            if (container.GetProperty("spaces").GetInt32() < 1)
            {
                Error(item, "item.container", "$.container.spaces", "A container needs at least 1 space.");
            }

            if (container.TryGetProperty("max_weight", out JsonElement maxW) && maxW.GetDecimal() < 0m)
            {
                Error(item, "item.container", "$.container.max_weight", "A container's max_weight cannot be negative.");
            }

            if (container.TryGetProperty("weight_multiplier", out JsonElement mult) && mult.GetDecimal() < 0m)
            {
                Error(item, "item.container", "$.container.weight_multiplier", "A container's weight_multiplier cannot be negative.");
            }
        }

        void CheckInventory(Definition campaign)
        {
                if (!campaign.Json.TryGetProperty("inventory", out _))
                {
                    return;
                }

                PackRules packs = PackRules.Of(campaign);
                if (packs.Spaces < 1)
                {
                    Error(campaign, "campaign.inventory", "$.inventory.spaces", $"A pack needs at least 1 space; spaces is {packs.Spaces}.");
                }

                if (packs.Columns < 1)
                {
                    Error(campaign, "campaign.inventory", "$.inventory.columns", $"A grid row needs at least 1 space; columns is {packs.Columns}.");
                }
                else if (packs.Spaces % packs.Columns != 0)
                {
                    int below = packs.Spaces / packs.Columns * packs.Columns;
                    int above = below + packs.Columns;
                    Error(campaign, "campaign.inventory", "$.inventory.spaces",
                        $"spaces must fill whole rows of {packs.Columns} columns; {packs.Spaces} doesn't. Use {(below > 0 ? $"{below} or " : "")}{above}, or change columns.");
                }
    
        }
    }
}

/// <summary>
/// <c>{ "cells": [item copy or null, ...] }</c>: the shared pack, cell by
/// cell. An item copy that no longer reads is dropped with a warning and its
/// cell is left empty.
/// </summary>
public sealed class PackSection : StateSection<PartyPack>
{
    public override string Id => "pack";

    public override int Version => 1;

    public override PartyPack Create() => new();

    public override void Write(Utf8JsonWriter writer, PartyPack state)
    {
        writer.WriteStartArray("cells");
        foreach (ItemCopy? copy in state.Pack.CopyCells)
        {
            if (copy is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                CharacterFile.WriteItemCopy(writer, copy);
            }
        }

        writer.WriteEndArray();
        if (state.SpacesOverride is int spacesOverride)
        {
            writer.WriteNumber("spaces", spacesOverride);
        }
    }

    public override PartyPack Read(JsonElement json, StateReadContext context)
    {
        PartyPack state = new();
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("cells", out JsonElement cells) || cells.ValueKind != JsonValueKind.Array)
        {
            context.Dropped("$", "The pack state must be an object { \"cells\": [...] }; the party's shared pack starts empty.");
            return state;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => property.Name is not ("cells" or "spaces")))
        {
            context.Dropped($"$.{property.Name}", $"'{property.Name}' is not a pack field. Fields: cells, spaces.");
        }

        if (json.TryGetProperty("spaces", out JsonElement spacesEl) && spacesEl.TryGetInt32(out int savedSpaces) && savedSpaces >= 1)
        {
            state.SpacesOverride = savedSpaces;
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        int index = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            bool dropped = false;
            void Drop(string path, string message)
            {
                dropped = true;
                context.Dropped(path, message);
            }

            if (cell.ValueKind != JsonValueKind.Null
                && CharacterFile.ReadItemCopy(cell, $"$.cells[{index}]", rules, Drop, Drop) is ItemCopy copy
                && !dropped)
            {
                state.Pack.Put(index, copy);
            }

            index++;
        }

        return state;
    }
}
