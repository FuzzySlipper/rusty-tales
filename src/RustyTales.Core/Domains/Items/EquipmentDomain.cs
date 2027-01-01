using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The party's items in hand: equip, unequip, move between places, split/merge stacks,
/// discard, identify, recharge, over <see cref="Equipment"/>, and use, over
/// <see cref="ItemUse"/>. What a character wears is saved with the character.
/// </summary>
public sealed class EquipmentDomain : ITalesDomain
{
    public string Id => "equipment";

    public string Description => "Equipping, moving, splitting, merging, discarding, identifying, recharging, and using the party's items.";

    /// <summary><c>{ "op": "equip_item", "member": "ada.1", "place": "stash:party.1:0" }</c>.</summary>
    public static DefinitionType EquipItemOp { get; } = new(
        "equip_item",
        "Equips a carried item copy onto a party member by opaque EntityPlace handle (from items_in/pack), pack cell, or item ID, enforcing eligibility, slot capacity, and curse rules.",
        [
            new("member", new TextKind(), true, "Character ID of the party member who will wear the item."),
            new("place", new TextKind(), true, "Opaque EntityPlace handle of a carried pack copy (for example \"stash:party.1:0\" or \"pack:tale.ada:1\"), pack cell, or item ID."),
            new("slot", new TextKind(), false, "Optional target equipment slot (for example \"hand\" or \"ring/2\"); omit to equip into whichever slot takes the item."),
        ],
        """{ "op": "equip_item", "member": "ada.1", "place": "stash:party.1:0" }""");

    /// <summary><c>{ "op": "unequip_item", "place": "worn:ada.1:hand:0" }</c>.</summary>
    public static DefinitionType UnequipItemOp { get; } = new(
        "unequip_item",
        "Unequips an equipped item copy back into the member's pack by opaque EntityPlace handle (from character(id).belongings.equipment or items_in), slot, or item ID, enforcing curse and pack-capacity rules.",
        [
            new("place", new TextKind(), true, "Opaque EntityPlace handle of an equipped copy (for example \"worn:ada.1:hand:0\"), slot (\"hand\", \"ring/2\"), or item ID."),
            new("member", new TextKind(), false, "Character ID of the party member. Optional when place is a worn:<character id>:... EntityPlace handle; required otherwise."),
        ],
        """{ "op": "unequip_item", "member": "ada.1", "place": "worn:ada.1:hand:0" }""");

    /// <summary><c>{ "op": "use_item", "member": "ada.1", "item": "rules:wand", "power": 3, "context": "field" }</c>.</summary>
    public static DefinitionType UseItemOp { get; } = new(
        "use_item",
        "Uses a carried or equipped item copy in a given context (invoking item.use, device_spell, or declarative use).",
        [
            new("member", new TextKind(), true, "The acting party member's character ID."),
            new("item", new TextKind(), true, "Item ID, pack cell, or canonical EntityPlace handle."),
            new("target", new TextKind(), false, "Optional target member token or target argument."),
            new("power", new NumberKind(), false, "Optional positive cast power level (for device_spell or item.use hooks)."),
            new("context", new TextKind(), false, "Optional context name (default \"field\"; e.g. \"field\", \"menu\", \"character\", \"combat\", or custom)."),
            new("spell", new TextKind(), false, "Optional spell ID/name to select when using a multi-spell scroll or device."),
            new("allow_equipped", new BooleanKind(), false, "When true, allows targeting an equipped item by ID."),
        ],
        """{ "op": "use_item", "member": "ada.1", "item": "rules:wand_fire", "target": "borin.2", "power": 3, "context": "field" }""");

    /// <summary><c>{ "op": "split_item", "place": "pack:tale.ada:0", "count": 5 }</c>.</summary>
    public static DefinitionType SplitItemOp { get; } = new(
        "split_item",
        "Splits a count off a stackable item copy in a pack into a free cell in the same pack.",
        [
            new("place", new TextKind(), true, "Pack cell or canonical EntityPlace handle of the stackable copy."),
            new("count", new NumberKind(), true, "Number of units to split off (1 .. copy.count - 1)."),
        ],
        """{ "op": "split_item", "place": "stash:party.1:0", "count": 5 }""");

    /// <summary><c>{ "op": "merge_items", "from": "stash:party.1:1", "to": "stash:party.1:0" }</c>.</summary>
    public static DefinitionType MergeItemsOp { get; } = new(
        "merge_items",
        "Merges a stackable item copy into a compatible copy in another pack cell, respecting max_stack.",
        [
            new("from", new TextKind(), true, "Source pack cell or EntityPlace handle."),
            new("to", new TextKind(), true, "Destination pack cell or EntityPlace handle."),
        ],
        """{ "op": "merge_items", "from": "stash:party.1:1", "to": "stash:party.1:0" }""");

    /// <summary><c>{ "op": "identify_item", "member": "ada.1", "place": "stash:party.1:0", "context": "field" }</c>.</summary>
    public static DefinitionType IdentifyItemOp { get; } = new(
        "identify_item",
        "Attempts to identify an item copy (asking item.identify unless force is true, then running the default identify check or marking identified when forced).",
        [
            new("member", new TextKind(), true, "The acting party member's character ID."),
            new("place", new TextKind(), false, "Optional pack cell, slot, or EntityPlace handle (defaults to first unidentified carried item)."),
            new("context", new TextKind(), false, "Optional identify context (default \"script\")."),
            new("force", new BooleanKind(), false, "When true, bypasses item.identify and class checks and marks the copy identified directly."),
        ],
        """{ "op": "identify_item", "member": "ada.1", "place": "stash:party.1:0", "force": true }""");

    /// <summary><c>{ "op": "recharge_item", "member": "ada.1", "place": "stash:party.1:0", "add": 3 }</c>.</summary>
    public static DefinitionType RechargeItemOp { get; } = new(
        "recharge_item",
        "Recharges (or destroys when destroy is true) a charged item copy, asking item.recharge unless force is true.",
        [
            new("member", new TextKind(), true, "The acting party member's character ID."),
            new("place", new TextKind(), true, "Pack cell, slot, or EntityPlace handle of the item copy."),
            new("add", new NumberKind(), false, "Optional charges to add (omitted fills to max_charges)."),
            new("context", new TextKind(), false, "Optional recharge context (default \"script\")."),
            new("destroy", new BooleanKind(), false, "When true (and not intercepted by item.recharge), destroys the item copy."),
            new("force", new BooleanKind(), false, "When true, bypasses item.recharge and applies the recharge or destruction directly."),
        ],
        """{ "op": "recharge_item", "member": "ada.1", "place": "stash:party.1:0", "add": 4, "force": true }""");

    /// <summary><c>{ "op": "set_all_item_state", "state": "broken", "value": false, "only_where_equals": true }</c>.</summary>
    public static DefinitionType SetAllItemStateOp { get; } = new(
        "set_all_item_state",
        "Updates a carried or built-in item state key across all matching item copies held by one party member or the whole active party (for example bulk repair, bulk uncurse, or bulk corrosion).",
        [
            new("state", new TextKind(), true, "Item state key to update (for example \"broken\", \"cursed\", \"identified\", \"charges\", or a declared item_state)."),
            new("value", new ScalarKind(), true, "New scalar value (boolean, number, or text) matching the state key's type."),
            new("member", new TextKind(), false, "Optional party member character ID; omit to apply across the entire active party (every member's equipment/pack plus shared inventory)."),
            new("scope", new EnumKind(["all", "worn", "pack"]), false, "Which item locations to update: \"all\" (default), \"worn\", or \"pack\"."),
            new("only_where_equals", new ScalarKind(), false, "Optional current-value filter: update only copies whose current value for state equals this value."),
            new("tag", new TextKind(), false, "Optional item tag filter: update only copies whose item definition carries this tag."),
            new("kind", new TextKind(), false, "Optional item kind filter (for example \"weapon\" or \"armour\")."),
        ],
        """{ "op": "set_all_item_state", "state": "broken", "value": false, "only_where_equals": true }""");

    public void Register(DomainRegistration domain)
    {
        domain.TargetProvider(new Systemic.WornItemTargetProvider());
        domain.Command(new EquipCommand(equip: true));
        domain.Command(new EquipCommand(equip: false));
        domain.Command(new MoveCommand());
        domain.Command(new SplitCommand());
        domain.Command(new MergeCommand());
        domain.Command(new StowCommand());
        domain.Command(new UnpackCommand());
        domain.Command(new ContentsCommand());
        domain.Command(new DiscardCommand());
        domain.Command(new IdentifyCommand());
        domain.Command(new RechargeCommand());
        domain.Command(new UseCommand());
        domain.ScriptOperation(new ScriptOperation(EquipItemOp, ApplyEquipItemOp));
        domain.ScriptOperation(new ScriptOperation(UnequipItemOp, ApplyUnequipItemOp));
        domain.ScriptOperation(new ScriptOperation(UseItemOp, ApplyUseItemOp));
        domain.ScriptOperation(new ScriptOperation(SplitItemOp, ApplySplitItemOp));
        domain.ScriptOperation(new ScriptOperation(MergeItemsOp, ApplyMergeItemsOp));
        domain.ScriptOperation(new ScriptOperation(IdentifyItemOp, ApplyIdentifyItemOp));
        domain.ScriptOperation(new ScriptOperation(RechargeItemOp, ApplyRechargeItemOp));
        domain.ScriptOperation(new ScriptOperation(SetAllItemStateOp, ApplySetAllItemStateOp));
        domain.Fact("equipped", "A member puts on an item copy.");
        domain.Fact("unequipped", "A member takes off an item copy.");
        domain.Fact("stowed", "An item moved to another pack cell or slot.");
        domain.Fact("discarded", "An item taken out of the game to free its space.");
        domain.ClockWork(new ClockWork("party.days", ClockPhase.Effects,
            context => CampaignContext.Of(context).Runner.Upkeep.NextDayDeadline(),
            context => CampaignContext.Of(context).Runner.Upkeep.ExpireConditions(CampaignContext.Of(context).Dice, CampaignContext.Of(context).FactSink)));
        domain.ClockWork(new ClockWork("party.features", ClockPhase.Effects,
            context => CampaignContext.Of(context).Runner.Upkeep.NextFeatureDeadline(),
            context => CampaignContext.Of(context).Runner.Upkeep.ExpireFeatureTimers(CampaignContext.Of(context).FactSink)));
        domain.MovementStep(new MovementStep(MovementPhase.Presence, "equipment.antimagic", static (context, move) =>
        {
            if (!move.IsParty || (move.Continuous && !move.EnteredNewCell))
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            CampaignState state = campaign.Campaign;
            if (campaign.Runner.Grid.CellFlag(state.Area, state.X, state.Y, "antimagic"))
            {
                campaign.Runner.Upkeep.DispelAntiMagicConditions(campaign.Dice, campaign.FactSink);
            }

            return MovementOutcome.Continue;
        }));
        domain.MovementStep(new MovementStep(MovementPhase.Upkeep, "equipment.upkeep", static (context, move) =>
        {
            if (!move.IsParty || !move.HasTravelStep)
            {
                return MovementOutcome.Continue;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Upkeep.AdvanceStep(context.Dice, campaign.FactSink);
            return campaign.Campaign.Ended ? MovementOutcome.Stop : MovementOutcome.Continue;
        }));
    }

    private static string RequireText(JsonElement json, string field, string opName) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : throw new ScriptValueException($"{opName} needs {field}, as non-empty text");

    private static void ApplyEquipItemOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("equip_item cannot run while a turn-based combat is active.");
        }

        int member = ScriptMembers.Require(campaign, json, "equip_item");
        string place = RequireText(json, "place", "equip_item");
        string? slot = json.TryGetProperty("slot", out JsonElement slotEl) && slotEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(slotEl.GetString())
            ? slotEl.GetString()!.Trim()
            : null;
        List<Kernel.Facts.PlayFact> local = [];
        campaign.Runner.Equipment.Equip(member, place, local, slot);
        if (local.OfType<RefusedFact>().FirstOrDefault() is RefusedFact refused)
        {
            throw new ScriptRefusedException(refused.Reason);
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyUnequipItemOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("unequip_item cannot run while a turn-based combat is active.");
        }

        string place = RequireText(json, "place", "unequip_item");
        int member;
        if (json.TryGetProperty("member", out JsonElement memberEl) && memberEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(memberEl.GetString()))
        {
            member = ScriptMembers.Require(campaign, json, "unequip_item");
        }
        else if (Conditions.EntityPlace.TryParse(place, out Conditions.EntityPlace? parsedWorn)
            && parsedWorn is { Kind: Conditions.EntityPlaceKind.WornItem, ContainerPath.Count: 0 })
        {
            int index = campaign.Campaign.Party.FindIndex(character => character.Id == parsedWorn.CharacterId);
            if (index < 0)
            {
                throw new ScriptRefusedException($"unequip_item: '{place}' does not name an active party member.");
            }

            member = index + 1;
        }
        else
        {
            throw new ScriptValueException("unequip_item needs member, as text (unless place is a valid worn:<character-id>:... EntityPlace handle)");
        }

        List<Kernel.Facts.PlayFact> local = [];
        campaign.Runner.Equipment.Unequip(member, place, local);
        if (local.OfType<RefusedFact>().FirstOrDefault() is RefusedFact refused)
        {
            throw new ScriptRefusedException(refused.Reason);
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyUseItemOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "use_item");
        string item = RequireText(json, "item", "use_item");
        string? rawTarget = json.TryGetProperty("target", out JsonElement targetEl) && targetEl.ValueKind == JsonValueKind.String
            ? targetEl.GetString()
            : null;
        int? targetMember = ScriptMembers.Find(campaign.Campaign.Party, rawTarget) is Character targeted
            ? campaign.Campaign.Party.IndexOf(targeted) + 1
            : null;
        int? power = json.TryGetProperty("power", out JsonElement powEl) && powEl.ValueKind == JsonValueKind.Number
            ? powEl.GetInt32()
            : null;
        string useContext = json.TryGetProperty("context", out JsonElement ctxEl) && ctxEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ctxEl.GetString())
            ? ctxEl.GetString()!.Trim()
            : "field";
        string? requestedSpell = json.TryGetProperty("spell", out JsonElement spellEl) && spellEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(spellEl.GetString())
            ? spellEl.GetString()!.Trim()
            : null;
        bool allowEquipped = json.TryGetProperty("allow_equipped", out JsonElement aeEl) && aeEl.ValueKind == JsonValueKind.True;
        campaign.Runner.ItemUse.Use(member, item, targetMember, campaign.Dice, campaign.FactSink, allowEquipped, power, useContext, rawTarget, requestedSpell);
    }

    private static void ApplySplitItemOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string place = RequireText(json, "place", "split_item");
        if (!json.TryGetProperty("count", out JsonElement countEl) || countEl.ValueKind != JsonValueKind.Number)
        {
            throw new ScriptValueException("split_item needs count, as a number");
        }

        campaign.Runner.Equipment.Split(place, countEl.GetInt32(), campaign.FactSink);
    }

    private static void ApplyMergeItemsOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string from = RequireText(json, "from", "merge_items");
        string to = RequireText(json, "to", "merge_items");
        campaign.Runner.Equipment.Merge(from, to, campaign.FactSink);
    }

    private static void ApplyIdentifyItemOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "identify_item");
        string? place = json.TryGetProperty("place", out JsonElement placeEl) && placeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(placeEl.GetString())
            ? placeEl.GetString()!.Trim()
            : null;
        string idContext = json.TryGetProperty("context", out JsonElement ctxEl) && ctxEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ctxEl.GetString())
            ? ctxEl.GetString()!.Trim()
            : "script";
        bool force = json.TryGetProperty("force", out JsonElement forceEl) && forceEl.ValueKind == JsonValueKind.True;
        campaign.Runner.Equipment.Identify(member, place, campaign.Dice, campaign.FactSink, idContext, force);
    }

    private static void ApplyRechargeItemOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "recharge_item");
        string place = RequireText(json, "place", "recharge_item");
        int? add = json.TryGetProperty("add", out JsonElement addEl) && addEl.ValueKind == JsonValueKind.Number
            ? addEl.GetInt32()
            : null;
        string rcContext = json.TryGetProperty("context", out JsonElement ctxEl) && ctxEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ctxEl.GetString())
            ? ctxEl.GetString()!.Trim()
            : "script";
        bool destroy = json.TryGetProperty("destroy", out JsonElement destroyEl) && destroyEl.ValueKind == JsonValueKind.True;
        bool force = json.TryGetProperty("force", out JsonElement forceEl) && forceEl.ValueKind == JsonValueKind.True;
        campaign.Runner.Equipment.Recharge(member, place, add, rcContext, destroy, force, campaign.Dice, campaign.FactSink);
    }

    private static Kernel.Expressions.Value RequireScalar(JsonElement json, string field, string opName)
    {
        if (!json.TryGetProperty(field, out JsonElement el))
        {
            throw new ScriptValueException($"{opName} needs {field}");
        }

        return el.ValueKind switch
        {
            JsonValueKind.True => Kernel.Expressions.Value.Of(true),
            JsonValueKind.False => Kernel.Expressions.Value.Of(false),
            JsonValueKind.Number => Kernel.Expressions.Value.Of(el.GetDecimal()),
            JsonValueKind.String => Kernel.Expressions.Value.Of(el.GetString()!),
            _ => throw new ScriptValueException($"{opName} {field} must be a boolean, number, or string"),
        };
    }

    private static Kernel.Expressions.Value? OptionalScalar(JsonElement json, string field, string opName)
    {
        if (!json.TryGetProperty(field, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return el.ValueKind switch
        {
            JsonValueKind.True => Kernel.Expressions.Value.Of(true),
            JsonValueKind.False => Kernel.Expressions.Value.Of(false),
            JsonValueKind.Number => Kernel.Expressions.Value.Of(el.GetDecimal()),
            JsonValueKind.String => Kernel.Expressions.Value.Of(el.GetString()!),
            _ => throw new ScriptValueException($"{opName} {field} must be a boolean, number, or string"),
        };
    }

    private static void ApplySetAllItemStateOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string stateKey = RequireText(json, "state", "set_all_item_state");
        Kernel.Expressions.Value newValue = RequireScalar(json, "value", "set_all_item_state");
        Kernel.Expressions.Value? onlyWhereEquals = OptionalScalar(json, "only_where_equals", "set_all_item_state");
        string scope = json.TryGetProperty("scope", out JsonElement scopeEl) && scopeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(scopeEl.GetString())
            ? scopeEl.GetString()!.Trim().ToLowerInvariant()
            : "all";
        if (scope is not ("all" or "worn" or "pack"))
        {
            throw new ScriptValueException($"set_all_item_state scope must be 'all', 'worn', or 'pack', got '{scope}'");
        }

        string? tagFilter = json.TryGetProperty("tag", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tagEl.GetString())
            ? tagEl.GetString()!.Trim()
            : null;
        string? kindFilter = json.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(kindEl.GetString())
            ? kindEl.GetString()!.Trim()
            : null;

        bool includeWorn = scope is "all" or "worn";
        bool includePack = scope is "all" or "pack";
        bool singleMember = json.TryGetProperty("member", out JsonElement memberEl) && memberEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(memberEl.GetString());
        List<Character> targets = singleMember
            ? [campaign.Campaign.Party[ScriptMembers.Require(campaign, json, "set_all_item_state") - 1]]
            : [.. campaign.Campaign.Party];

        bool changedAny = false;
        foreach (Character character in targets)
        {
            if (includeWorn)
            {
                for (int i = 0; i < character.Equipment.Count; i++)
                {
                    ItemCopy copy = character.Equipment.CopyAt(i);
                    if (TryApplyStateTree(copy, character.Name, out ItemCopy updated))
                    {
                        character.Equipment.SetCopy(i, updated);
                        changedAny = true;
                    }
                }
            }

            if (includePack)
            {
                for (int i = 0; i < character.Pack.CopyCells.Count; i++)
                {
                    if (character.Pack.CopyAt(i) is ItemCopy copy && TryApplyStateTree(copy, character.Name, out ItemCopy updated))
                    {
                        character.Pack.Put(i, updated);
                        changedAny = true;
                    }
                }
            }
        }

        if (!singleMember && includePack && campaign.Runner.Packs.Shared)
        {
            for (int i = 0; i < campaign.Campaign.Inventory.CopyCells.Count; i++)
            {
                if (campaign.Campaign.Inventory.CopyAt(i) is ItemCopy copy && TryApplyStateTree(copy, "The party", out ItemCopy updated))
                {
                    campaign.Campaign.Inventory.Put(i, updated);
                    changedAny = true;
                }
            }
        }

        if (changedAny)
        {
            campaign.Campaign.Domains.Find(Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
        }

        bool TryApplyStateTree(ItemCopy copy, string holderName, out ItemCopy updated)
        {
            ItemCopy current = copy;
            bool changed = false;
            if (TryApplyState(current, out ItemCopy selfUpdated))
            {
                current = selfUpdated;
                campaign.FactSink.Add(new ItemStateFact(holderName, current.DisplayName, stateKey, newValue));
                changed = true;
            }

            if (current.Contents.Count > 0)
            {
                ItemCopy?[]? nextContents = null;
                for (int c = 0; c < current.Contents.Count; c++)
                {
                    if (current.Contents[c] is ItemCopy child && TryApplyStateTree(child, holderName, out ItemCopy childUpdated))
                    {
                        if (nextContents is null)
                        {
                            nextContents = new ItemCopy?[current.Contents.Count];
                            for (int j = 0; j < current.Contents.Count; j++)
                            {
                                nextContents[j] = current.Contents[j];
                            }
                        }

                        nextContents[c] = childUpdated;
                        changed = true;
                    }
                }

                if (nextContents is not null)
                {
                    current = current.WithContents(nextContents);
                }
            }

            updated = current;
            return changed;
        }

        bool TryApplyState(ItemCopy copy, out ItemCopy updated)
        {
            updated = copy;
            if (!copy.Carries(stateKey) || copy.State[stateKey].Type != newValue.Type)
            {
                return false;
            }

            if (onlyWhereEquals is Kernel.Expressions.Value expected && copy.State[stateKey] != expected)
            {
                return false;
            }

            if (kindFilter is not null
                && (!copy.Item.Json.TryGetProperty("kind", out JsonElement itemKindEl)
                    || !string.Equals(itemKindEl.GetString(), kindFilter, StringComparison.Ordinal)))
            {
                return false;
            }

            if (tagFilter is not null
                && (!copy.Item.Json.TryGetProperty("tags", out JsonElement tagsEl)
                    || tagsEl.ValueKind != JsonValueKind.Array
                    || !tagsEl.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && string.Equals(t.GetString(), tagFilter, StringComparison.Ordinal))))
            {
                return false;
            }

            if (copy.State[stateKey] == newValue)
            {
                return false;
            }

            updated = copy.With(stateKey, newValue);
            return true;
        }
    }

    private sealed class SplitCommand : Command<(string Place, int Count)>
    {
        public override string Verb => "split";

        public override IReadOnlyList<string> Syntax => ["split <place> <count>"];

        public override string Description => "Splits a count off a stackable item copy in a pack into a free cell.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string Place, int Count) payload)
        {
            payload = default;
            if (words.Count != 3 || !int.TryParse(words[2], out int count))
            {
                return false;
            }

            payload = (words[1], count);
            return true;
        }

        public override void Run(DomainContext context, (string Place, int Count) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.Split(payload.Place, payload.Count, campaign.FactSink);
        }
    }

    private sealed class MergeCommand : Command<(string From, string To)>
    {
        public override string Verb => "merge";

        public override IReadOnlyList<string> Syntax => ["merge <from> <to>"];

        public override string Description => "Merges a stackable item copy into a compatible copy in another pack cell.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string From, string To) payload)
        {
            payload = default;
            if (words.Count != 3)
            {
                return false;
            }

            payload = (words[1], words[2]);
            return true;
        }

        public override void Run(DomainContext context, (string From, string To) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.Merge(payload.From, payload.To, campaign.FactSink);
        }
    }

    private sealed class RechargeCommand : Command<(int Member, string Place, int? Add, string Context)>
    {
        public override string Verb => "recharge";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["recharge <member> <place> [add] [--context <ctx>]"];

        public override string Description => "Recharges a charged item copy (invoking item.recharge hooks when registered).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Place, int? Add, string Context) payload)
        {
            payload = default;
            if (words.Count < 3 || !CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int member))
            {
                return false;
            }

            string place = words[2];
            int? add = null;
            string ctx = "field";
            for (int i = 3; i < words.Count; i++)
            {
                if (words[i].Equals("--context", StringComparison.OrdinalIgnoreCase) && i + 1 < words.Count)
                {
                    ctx = words[++i];
                }
                else if (add is null && int.TryParse(words[i], out int parsedAdd))
                {
                    add = parsedAdd;
                }
                else
                {
                    return false;
                }
            }

            payload = (member, place, add, ctx);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Place, int? Add, string Context) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.Recharge(payload.Member, payload.Place, payload.Add, payload.Context, destroy: false, force: false, context.Dice, campaign.FactSink);
        }
    }

    private sealed class EquipCommand(bool equip) : Command<(int Member, string Item)>
    {
        public override string Verb => equip ? "equip" : "unequip";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => [equip ? "equip <member> <item-or-place>" : "unequip <member> <item-or-slot>"];

        public override string Description => equip
            ? "Puts a carried item on the member, by its id or its place."
            : "Takes an item off the member into a pack, by its id or its slot.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Item) payload)
        {
            payload = default;
            if (words.Count < 3 || !CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int member))
            {
                return false;
            }

            payload = (member, words.Count == 3 ? words[2] : string.Join(" ", words.Skip(2)));
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Item) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (equip)
            {
                campaign.Runner.Equipment.Equip(payload.Member, payload.Item, campaign.FactSink);
            }
            else
            {
                campaign.Runner.Equipment.Unequip(payload.Member, payload.Item, campaign.FactSink);
            }
        }
    }

    private sealed class MoveCommand : Command<(string From, string To)?>
    {
        public override string Verb => "move";

        public override IReadOnlyList<string> Syntax => ["move <from> <to>"];

        public override string Description => "Moves an item between pack cells and members' slots; one moved onto another swaps with it.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string From, string To)? payload)
        {
            payload = null;
            if (words.Count >= 2 && (words[1].Contains(',') || int.TryParse(words[1], out _)))
            {
                return true;
            }

            if (words.Count != 3)
            {
                return false;
            }

            if (ContinuousWorldDomain.IsActive(CampaignContext.Of(context).Campaign)
                && ContinuousWorldDomain.IsMoveDirection(words[1]))
            {
                return false;
            }

            payload = (words[1], words[2]);
            return true;
        }

        public override string? Refusal(DomainContext context, (string From, string To)? payload) => payload is null
            ? "Use north, south, east, or west (or forward/back/left/right) to walk on the map; 'move <from> <to>' rearranges inventory items."
            : null;

        public override void Run(DomainContext context, (string From, string To)? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.MoveItem(payload!.Value.From, payload.Value.To, campaign.FactSink);
        }
    }

    private sealed class StowCommand : Command<(string From, string Container)>
    {
        public override string Verb => "stow";

        public override IReadOnlyList<string> Syntax => ["stow <from> <container>"];

        public override string Description => "Stows an item from a pack or container cell inside a container (supports nested paths like pack/1:1).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string From, string Container) payload)
        {
            payload = default;
            if (words.Count != 3 || !words[0].Equals("stow", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            payload = (words[1], words[2]);
            return true;
        }

        public override void Run(DomainContext context, (string From, string Container) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.StowInContainer(payload.From, payload.Container, campaign.FactSink);
        }
    }

    private sealed class UnpackCommand : Command<(string Container, int Slot, string? To)>
    {
        public override string Verb => "unpack";

        public override IReadOnlyList<string> Syntax => ["unpack <container> <slot> [to]", "unpack <place> [to]"];

        public override string Description => "Takes an item out of a container slot (1-based) or nested EntityPlace handle into a pack cell or the pack's first free space.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string Container, int Slot, string? To) payload)
        {
            payload = default;
            if (!words[0].Equals("unpack", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (words.Count is 2 or 3
                && Conditions.EntityPlace.TryParse(words[1], out Conditions.EntityPlace? parsed)
                && parsed is not null
                && parsed.ContainerPath.Count > 0)
            {
                int slot = parsed.ContainerPath[^1] + 1;
                int slash = parsed.Key.LastIndexOf('/');
                string parentKey = slash > 0 ? parsed.Key[..slash] : parsed.Key;
                payload = (parentKey, slot, words.Count == 3 ? words[2] : null);
                return true;
            }

            if (words.Count is < 3 or > 4 || !int.TryParse(words[2], out int parsedSlot))
            {
                return false;
            }

            payload = (words[1], parsedSlot, words.Count == 4 ? words[3] : null);
            return true;
        }

        public override void Run(DomainContext context, (string Container, int Slot, string? To) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.UnpackFromContainer(payload.Container, payload.Slot, payload.To, campaign.FactSink);
        }
    }

    private sealed class ContentsCommand : Command<string>
    {
        public override string Verb => "contents";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["contents <container>"];

        public override string Description => "Lists the items, nested containers and weight inside a container.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = words.Count == 2 ? words[1] : "";
            return words.Count == 2 && words[0].Equals("contents", StringComparison.OrdinalIgnoreCase);
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.ShowContents(payload, campaign.FactSink);
        }
    }

    private sealed class DiscardCommand : Command<string>
    {
        public override string Verb => "discard";

        public override IReadOnlyList<string> Syntax => ["discard <place>"];

        public override string Description => "Takes the item at a place out of the game to free its space.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = words.Count == 2 ? words[1] : "";
            return words.Count == 2;
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.Discard(payload, campaign.FactSink);
        }
    }

    private sealed class IdentifyCommand : Command<(int Member, string? Place, string Context)>
    {
        public override string Verb => "identify";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["identify <member> [--context <ctx>]", "identify <member> <place> [--context <ctx>]"];

        public override string Description => "The member tries to identify an unidentified item they carry, or the one at a place. In an open shop, identify <n> pays the shop instead.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string? Place, string Context) payload)
        {
            payload = default;
            CampaignContext campaign = CampaignContext.Of(context);
            if ((campaign.Rules.Domains.OpenGate(context.State) is ({ } gate, _) && gate.Verbs.Contains(Verb))
                || words.Count < 2
                || !CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, words[1], out int member))
            {
                return false;
            }

            string? place = null;
            string ctx = "field";
            for (int i = 2; i < words.Count; i++)
            {
                if (words[i].Equals("--context", StringComparison.OrdinalIgnoreCase) && i + 1 < words.Count)
                {
                    ctx = words[++i];
                }
                else if (place is null)
                {
                    place = words[i];
                }
                else
                {
                    return false;
                }
            }

            payload = (member, place, ctx);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string? Place, string Context) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Equipment.Identify(payload.Member, payload.Place, context.Dice, campaign.FactSink, payload.Context);
        }
    }

    private sealed class UseCommand : Command<(int Member, string Item, int? Target, string? TargetToken, int? Power, string Context, string? Spell)>
    {
        private static readonly string[] Aims = ["on", "with", "at"];

        public override string Verb => "use";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["use <member> <item> [--spell <id>] [--power <n>] [--context <ctx>]", "use <member> <item> <member> [--spell <id>] [--power <n>] [--context <ctx>]"];

        public override string Description => "The member uses a carried or device item, on themselves or on another member. use <item> on <target> uses it on something in the world instead.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Item, int? Target, string? TargetToken, int? Power, string Context, string? Spell) payload)
        {
            payload = default;
            IReadOnlyList<Characters.Character> party = CampaignContext.Of(context).Campaign.Party;
            if (words.Skip(1).Any(word => Aims.Contains(word, StringComparer.OrdinalIgnoreCase))
                || words.Count < 3
                || !CampaignRunner.TryResolveMemberToken(party, words[1], out int member))
            {
                return false;
            }

            string item = words[2];
            int? target = null;
            string? targetToken = null;
            int? power = null;
            string ctx = "field";
            string? spell = null;
            for (int i = 3; i < words.Count; i++)
            {
                if (words[i].Equals("--power", StringComparison.OrdinalIgnoreCase) && i + 1 < words.Count && int.TryParse(words[i + 1], out int parsedPower))
                {
                    power = parsedPower;
                    i++;
                }
                else if (words[i].Equals("--context", StringComparison.OrdinalIgnoreCase) && i + 1 < words.Count)
                {
                    ctx = words[++i];
                }
                else if (words[i].Equals("--spell", StringComparison.OrdinalIgnoreCase) && i + 1 < words.Count)
                {
                    spell = words[++i];
                }
                else if (target is null && targetToken is null)
                {
                    if (CampaignRunner.TryResolveMemberToken(party, words[i], out int resolvedTarget))
                    {
                        target = resolvedTarget;
                        targetToken = words[i];
                    }
                    else
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }

            payload = (member, item, target, targetToken, power, ctx, spell);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Item, int? Target, string? TargetToken, int? Power, string Context, string? Spell) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.ItemUse.Use(payload.Member, payload.Item, payload.Target, context.Dice, campaign.FactSink, requestedPower: payload.Power, context: payload.Context, targetToken: payload.TargetToken, requestedSpell: payload.Spell);
        }
    }
}
