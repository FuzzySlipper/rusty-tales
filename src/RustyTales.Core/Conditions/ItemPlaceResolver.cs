using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Conditions;

/// <summary>One item copy enumerated from a holder with its canonical opaque <see cref="EntityPlace"/> and human display location.</summary>
internal sealed record EnumeratedItemCopy(
    EntityPlace Place,
    ItemCopy Copy,
    int? DisplayCell,
    string? DisplayMember,
    string? DisplaySlot,
    int? EquipmentIndex = null);

/// <summary>Live handle to one existing item copy addressed by an <see cref="EntityPlace"/>.</summary>
internal sealed record ResolvedItemPlace(
    EntityPlace Place,
    ItemCopy Copy,
    Func<ItemCopy?> Read,
    Action Take,
    Action<ItemCopy> Replace,
    string HolderLabel,
    string SourceKind,
    string SourceId,
    string SourceOwner,
    string TheftPolicy,
    Definition? OnTheft,
    int? DisplayCell,
    string? DisplayMember,
    string? DisplaySlot);

/// <summary>
/// Canonical item-copy enumeration and resolution over <see cref="EntityPlace"/> across all
/// existing item holders: shared and member packs, worn equipment, board-object containers,
/// floor stacks, actor inventories, and town vault storage (including nested item containers).
/// </summary>
internal static class ItemPlaceResolver
{
    public static string SlotOfItem(RuleSet rules, Definition item)
    {
        if (item.Json.TryGetProperty("slot", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sEl.GetString()))
        {
            return sEl.GetString()!;
        }

        string kind = item.Json.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString()! : "gear";
        foreach (Definition slot in rules.OfType(DefinitionTypes.Slot))
        {
            if (slot.Json.TryGetProperty("accepts", out JsonElement acc) && acc.ValueKind == JsonValueKind.Array
                && acc.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && string.Equals(e.GetString(), kind, StringComparison.OrdinalIgnoreCase)))
            {
                return slot.Id;
            }
        }

        return kind;
    }

    public static IEnumerable<EnumeratedItemCopy> EnumeratePack(Pack pack, int memberIndex, string? memberName)
    {
        IReadOnlyList<ItemCopy?> cells = pack.CopyCells;
        for (int cell = 0; cell < cells.Count; cell++)
        {
            if (cells[cell] is ItemCopy copy)
            {
                yield return new EnumeratedItemCopy(
                    EntityPlace.PackItem(memberIndex, cell),
                    copy,
                    DisplayCell: cell + 1,
                    DisplayMember: memberName,
                    DisplaySlot: null);
            }
        }
    }

    public static IEnumerable<EnumeratedItemCopy> EnumerateEquipment(RuleSet rules, Character member, int memberIndex)
    {
        Dictionary<string, int> slotCounts = new(StringComparer.Ordinal);
        SlotPlacement?[] placements = EquipmentSlots.Place(rules, member.Equipment);
        for (int i = 0; i < member.Equipment.Count; i++)
        {
            ItemCopy copy = member.Equipment.CopyAt(i);
            string canonicalSlot = SlotOfItem(rules, copy.Item);
            int pos = slotCounts.GetValueOrDefault(canonicalSlot);
            slotCounts[canonicalSlot] = pos + 1;
            string? displaySlot = i < placements.Length && placements[i] is SlotPlacement placed ? placed.Slot.Id : canonicalSlot;
            yield return new EnumeratedItemCopy(
                EntityPlace.WornItem(memberIndex, canonicalSlot, pos),
                copy,
                DisplayCell: null,
                DisplayMember: member.Name,
                DisplaySlot: displaySlot,
                EquipmentIndex: i);
        }
    }

    public static IEnumerable<EnumeratedItemCopy> EnumerateVault(CampaignRunner runner)
    {
        VaultState? vault = runner.State.Domains.Find(VaultDomain.Section);
        if (vault is null)
        {
            yield break;
        }

        IReadOnlyList<ItemCopy?> cells = vault.Stored.CopyCells;
        for (int cell = 0; cell < cells.Count; cell++)
        {
            if (cells[cell] is ItemCopy copy)
            {
                yield return new EnumeratedItemCopy(
                    EntityPlace.VaultItem(cell),
                    copy,
                    DisplayCell: cell + 1,
                    DisplayMember: null,
                    DisplaySlot: null);
            }
        }
    }

    public static IEnumerable<EnumeratedItemCopy> EnumerateObject(CampaignRunner runner, Definition area, string objectId)
    {
        var container = runner.AreaObjects.ContainerOf(area, objectId);
        if (container is null)
        {
            yield break;
        }

        List<ItemCopy> contents = container.Value.Contents;
        for (int i = 0; i < contents.Count; i++)
        {
            yield return new EnumeratedItemCopy(
                EntityPlace.ObjectItem(area.QualifiedId, objectId, i),
                contents[i],
                DisplayCell: i + 1,
                DisplayMember: null,
                DisplaySlot: null);
        }
    }

    public static IEnumerable<EnumeratedItemCopy> EnumerateActor(CampaignRunner runner, Definition area, string actorId)
    {
        string actorOwner = runner.AreaObjects.OwnerOfActor(area, actorId);
        string effectiveOwner = string.Equals(actorOwner, "none", StringComparison.OrdinalIgnoreCase) ? $"actor:{actorId}" : actorOwner;
        List<ItemCopy>? contents = WorldSpellOperations.GetOrInitActorContainer(runner, area, actorId, effectiveOwner);
        if (contents is null)
        {
            yield break;
        }

        for (int i = 0; i < contents.Count; i++)
        {
            yield return new EnumeratedItemCopy(
                EntityPlace.ActorItem(area.QualifiedId, actorId, i),
                contents[i],
                DisplayCell: i + 1,
                DisplayMember: null,
                DisplaySlot: null);
        }
    }

    public static IEnumerable<EnumeratedItemCopy> EnumerateFloor(CampaignRunner runner, Definition area, int x, int y)
    {
        int idx = 0;
        foreach (FloorItem stack in runner.State.Features.FloorItems)
        {
            if (stack.Area == area && stack.X == x && stack.Y == y)
            {
                yield return new EnumeratedItemCopy(
                    EntityPlace.FloorItem(area.QualifiedId, x, y, idx),
                    stack.Copy,
                    DisplayCell: idx + 1,
                    DisplayMember: null,
                    DisplaySlot: null);
                idx++;
            }
        }
    }

    public static ResolvedItemPlace? TryResolve(CampaignRunner runner, string? placeKey) =>
        EntityPlace.TryParse(placeKey, out EntityPlace? parsed) && parsed is not null
            ? TryResolve(runner, parsed)
            : null;

    public static ResolvedItemPlace? TryResolve(CampaignRunner runner, EntityPlace place)
    {
        CampaignState state = runner.State;
        switch (place.Kind)
        {
            case EntityPlaceKind.PackItem:
            {
                Pack? pack;
                string label;
                string? memberName = null;
                if (place.MemberIndex == -1)
                {
                    pack = state.Inventory;
                    label = "pack";
                }
                else if (place.MemberIndex >= 0 && place.MemberIndex < state.Party.Count)
                {
                    Character member = state.Party[place.MemberIndex];
                    pack = member.Pack;
                    memberName = member.Name;
                    label = $"{member.Name}'s pack";
                }
                else
                {
                    return null;
                }

                int cell = place.Index;
                if (cell < 0 || cell >= pack.CopyCells.Count || pack.CopyAt(cell) is not ItemCopy rootCopy)
                {
                    return null;
                }

                return WrapNested(
                    place,
                    rootCopy,
                    readRoot: () => cell < pack.CopyCells.Count ? pack.CopyAt(cell) : null,
                    takeRoot: () => pack.RemoveAt(cell),
                    replaceRoot: updated => pack.Put(cell, updated),
                    holderLabel: label,
                    sourceKind: "pack",
                    sourceId: memberName ?? "pack",
                    sourceOwner: "party",
                    theftPolicy: "allow",
                    onTheft: null,
                    displayCell: place.ContainerPath.Count == 0 ? cell + 1 : null,
                    displayMember: memberName,
                    displaySlot: null);
            }

            case EntityPlaceKind.WornItem:
            {
                if (place.MemberIndex < 0 || place.MemberIndex >= state.Party.Count || string.IsNullOrEmpty(place.Slot))
                {
                    return null;
                }

                Character member = state.Party[place.MemberIndex];
                int eqIndex = FindEquipmentIndex(runner.Rules, member, place.Slot, place.SlotPosition);
                if (eqIndex < 0 || eqIndex >= member.Equipment.Count)
                {
                    return null;
                }

                ItemCopy rootCopy = member.Equipment.CopyAt(eqIndex);
                return WrapNested(
                    place,
                    rootCopy,
                    readRoot: () =>
                    {
                        int cur = FindEquipmentIndex(runner.Rules, member, place.Slot, place.SlotPosition);
                        return cur >= 0 && cur < member.Equipment.Count ? member.Equipment.CopyAt(cur) : null;
                    },
                    takeRoot: () =>
                    {
                        int cur = FindEquipmentIndex(runner.Rules, member, place.Slot, place.SlotPosition);
                        if (cur >= 0 && cur < member.Equipment.Count)
                        {
                            member.Equipment.RemoveAt(cur);
                        }
                    },
                    replaceRoot: updated =>
                    {
                        int cur = FindEquipmentIndex(runner.Rules, member, place.Slot, place.SlotPosition);
                        if (cur >= 0 && cur < member.Equipment.Count)
                        {
                            member.Equipment.SetCopy(cur, updated);
                        }
                    },
                    holderLabel: $"{member.Name}'s {place.Slot}",
                    sourceKind: "worn",
                    sourceId: $"{member.Name}:{place.Slot}",
                    sourceOwner: "party",
                    theftPolicy: "allow",
                    onTheft: null,
                    displayCell: null,
                    displayMember: member.Name,
                    displaySlot: place.Slot);
            }

            case EntityPlaceKind.VaultItem:
            {
                VaultState? vault = state.Domains.Find(VaultDomain.Section);
                if (vault is null)
                {
                    return null;
                }

                int cell = place.Index;
                if (cell < 0 || cell >= vault.Stored.CopyCells.Count || vault.Stored.CopyAt(cell) is not ItemCopy rootCopy)
                {
                    return null;
                }

                return WrapNested(
                    place,
                    rootCopy,
                    readRoot: () => cell < vault.Stored.CopyCells.Count ? vault.Stored.CopyAt(cell) : null,
                    takeRoot: () => vault.Stored.RemoveAt(cell),
                    replaceRoot: updated => vault.Stored.Put(cell, updated),
                    holderLabel: "vault",
                    sourceKind: "vault",
                    sourceId: "vault",
                    sourceOwner: "party",
                    theftPolicy: "allow",
                    onTheft: null,
                    displayCell: place.ContainerPath.Count == 0 ? cell + 1 : null,
                    displayMember: null,
                    displaySlot: null);
            }

            case EntityPlaceKind.ObjectItem:
            {
                if (string.IsNullOrEmpty(place.AreaId) || string.IsNullOrEmpty(place.TargetId))
                {
                    return null;
                }

                Definition? area = runner.Rules.Find(DefinitionTypes.Area, place.AreaId, out _);
                if (area is null)
                {
                    return null;
                }

                var container = runner.AreaObjects.ContainerOf(area, place.TargetId);
                if (container is null || place.Index < 0 || place.Index >= container.Value.Contents.Count)
                {
                    return null;
                }

                List<ItemCopy> contents = container.Value.Contents;
                int idx = place.Index;
                ItemCopy rootCopy = contents[idx];
                return WrapNested(
                    place,
                    rootCopy,
                    readRoot: () => idx < contents.Count ? contents[idx] : null,
                    takeRoot: () =>
                    {
                        if (idx < contents.Count)
                        {
                            contents.RemoveAt(idx);
                        }
                    },
                    replaceRoot: updated =>
                    {
                        if (idx < contents.Count)
                        {
                            contents[idx] = updated;
                        }
                    },
                    holderLabel: container.Value.Label,
                    sourceKind: "object",
                    sourceId: place.TargetId,
                    sourceOwner: container.Value.Owner,
                    theftPolicy: container.Value.TheftPolicy,
                    onTheft: container.Value.OnTheft,
                    displayCell: place.ContainerPath.Count == 0 ? idx + 1 : null,
                    displayMember: null,
                    displaySlot: null);
            }

            case EntityPlaceKind.ActorItem:
            {
                if (string.IsNullOrEmpty(place.AreaId) || string.IsNullOrEmpty(place.TargetId))
                {
                    return null;
                }

                Definition? area = runner.Rules.Find(DefinitionTypes.Area, place.AreaId, out _);
                if (area is null)
                {
                    return null;
                }

                string actorOwner = runner.AreaObjects.OwnerOfActor(area, place.TargetId);
                string effectiveOwner = string.Equals(actorOwner, "none", StringComparison.OrdinalIgnoreCase)
                    ? $"actor:{place.TargetId}"
                    : actorOwner;
                List<ItemCopy>? contents = WorldSpellOperations.GetOrInitActorContainer(runner, area, place.TargetId, effectiveOwner);
                if (contents is null || place.Index < 0 || place.Index >= contents.Count)
                {
                    return null;
                }

                int idx = place.Index;
                ItemCopy rootCopy = contents[idx];
                return WrapNested(
                    place,
                    rootCopy,
                    readRoot: () => idx < contents.Count ? contents[idx] : null,
                    takeRoot: () =>
                    {
                        if (idx < contents.Count)
                        {
                            contents.RemoveAt(idx);
                        }
                    },
                    replaceRoot: updated =>
                    {
                        if (idx < contents.Count)
                        {
                            contents[idx] = updated;
                        }
                    },
                    holderLabel: place.TargetId,
                    sourceKind: "actor",
                    sourceId: place.TargetId,
                    sourceOwner: effectiveOwner,
                    theftPolicy: "allow",
                    onTheft: null,
                    displayCell: place.ContainerPath.Count == 0 ? idx + 1 : null,
                    displayMember: null,
                    displaySlot: null);
            }

            case EntityPlaceKind.FloorItem:
            {
                if (string.IsNullOrEmpty(place.AreaId))
                {
                    return null;
                }

                Definition? area = runner.Rules.Find(DefinitionTypes.Area, place.AreaId, out _);
                if (area is null)
                {
                    return null;
                }

                int rawIndex = FindFloorRawIndex(state.Features.FloorItems, area, place.X, place.Y, place.Index);
                if (rawIndex < 0)
                {
                    return null;
                }

                FloorItem stack = state.Features.FloorItems[rawIndex];
                string cellOwner = runner.AreaObjects.OwnerOfCell(area, place.X, place.Y);
                return WrapNested(
                    place,
                    stack.Copy,
                    readRoot: () =>
                    {
                        int cur = FindFloorRawIndex(state.Features.FloorItems, area, place.X, place.Y, place.Index);
                        return cur >= 0 ? state.Features.FloorItems[cur].Copy : null;
                    },
                    takeRoot: () =>
                    {
                        int cur = FindFloorRawIndex(state.Features.FloorItems, area, place.X, place.Y, place.Index);
                        if (cur >= 0)
                        {
                            FloorItem current = state.Features.FloorItems[cur];
                            if (current.Count > 1)
                            {
                                current.Count--;
                            }
                            else
                            {
                                state.Features.FloorItems.RemoveAt(cur);
                            }
                        }
                    },
                    replaceRoot: updated =>
                    {
                        int cur = FindFloorRawIndex(state.Features.FloorItems, area, place.X, place.Y, place.Index);
                        if (cur >= 0)
                        {
                            FloorItem current = state.Features.FloorItems[cur];
                            state.Features.FloorItems[cur] = new FloorItem
                            {
                                Area = current.Area,
                                X = current.X,
                                Y = current.Y,
                                WorldX = current.WorldX,
                                WorldY = current.WorldY,
                                WorldZ = current.WorldZ,
                                Copy = updated,
                                Count = current.Count,
                            };
                        }
                    },
                    holderLabel: $"floor ({place.X},{place.Y})",
                    sourceKind: "floor",
                    sourceId: $"{place.X},{place.Y}",
                    sourceOwner: cellOwner,
                    theftPolicy: "allow",
                    onTheft: null,
                    displayCell: place.ContainerPath.Count == 0 ? place.Index + 1 : null,
                    displayMember: null,
                    displaySlot: null);
            }

            default:
                return null;
        }
    }

    public static int FindEquipmentIndex(RuleSet rules, Character member, string slot, int slotPosition)
    {
        int count = 0;
        for (int i = 0; i < member.Equipment.Count; i++)
        {
            if (string.Equals(SlotOfItem(rules, member.Equipment[i]), slot, StringComparison.Ordinal))
            {
                if (count == slotPosition)
                {
                    return i;
                }

                count++;
            }
        }

        return -1;
    }

    private static int FindFloorRawIndex(List<FloorItem> items, Definition area, int x, int y, int itemIndex)
    {
        int seen = 0;
        for (int i = 0; i < items.Count; i++)
        {
            FloorItem entry = items[i];
            if (entry.Area == area && entry.X == x && entry.Y == y)
            {
                if (seen == itemIndex)
                {
                    return i;
                }

                seen++;
            }
        }

        return -1;
    }

    private static ResolvedItemPlace? WrapNested(
        EntityPlace place,
        ItemCopy rootCopy,
        Func<ItemCopy?> readRoot,
        Action takeRoot,
        Action<ItemCopy> replaceRoot,
        string holderLabel,
        string sourceKind,
        string sourceId,
        string sourceOwner,
        string theftPolicy,
        Definition? onTheft,
        int? displayCell,
        string? displayMember,
        string? displaySlot)
    {
        if (place.ContainerPath.Count == 0)
        {
            return new ResolvedItemPlace(
                place,
                rootCopy,
                readRoot,
                takeRoot,
                replaceRoot,
                holderLabel,
                sourceKind,
                sourceId,
                sourceOwner,
                theftPolicy,
                onTheft,
                displayCell,
                displayMember,
                displaySlot);
        }

        ItemCopy? target = FollowPath(rootCopy, place.ContainerPath);
        if (target is null)
        {
            return null;
        }

        IReadOnlyList<int> path = place.ContainerPath;
        return new ResolvedItemPlace(
            place,
            target,
            Read: () => readRoot() is ItemCopy r ? FollowPath(r, path) : null,
            Take: () =>
            {
                if (readRoot() is ItemCopy r)
                {
                    replaceRoot(ReplaceAtPath(r, path, 0, null));
                }
            },
            Replace: updated =>
            {
                if (readRoot() is ItemCopy r)
                {
                    replaceRoot(ReplaceAtPath(r, path, 0, updated));
                }
            },
            HolderLabel: holderLabel,
            SourceKind: sourceKind,
            SourceId: sourceId,
            SourceOwner: sourceOwner,
            TheftPolicy: theftPolicy,
            OnTheft: onTheft,
            DisplayCell: displayCell,
            DisplayMember: displayMember,
            DisplaySlot: displaySlot);
    }

    private static ItemCopy? FollowPath(ItemCopy root, IReadOnlyList<int> path)
    {
        ItemCopy current = root;
        foreach (int slot in path)
        {
            if (slot < 0 || slot >= current.Contents.Count || current.Contents[slot] is not ItemCopy child)
            {
                return null;
            }

            current = child;
        }

        return current;
    }

    private static ItemCopy ReplaceAtPath(ItemCopy current, IReadOnlyList<int> path, int depth, ItemCopy? replacement)
    {
        int slot = path[depth];
        if (depth == path.Count - 1)
        {
            return current.PutInContainer(slot, replacement);
        }

        if (slot < 0 || slot >= current.Contents.Count || current.Contents[slot] is not ItemCopy child)
        {
            return current;
        }

        return current.PutInContainer(slot, ReplaceAtPath(child, path, depth + 1, replacement));
    }
}
