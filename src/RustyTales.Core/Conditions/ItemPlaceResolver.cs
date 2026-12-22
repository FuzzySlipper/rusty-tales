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
    int? EquipmentIndex = null,
    int? DisplaySlotPosition = null);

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
    string? DisplaySlot,
    int? DisplaySlotPosition = null,
    Func<Action>? TakeWithUndo = null);

/// <summary>
/// Canonical item-copy enumeration and resolution over <see cref="EntityPlace"/> across all
/// existing item holders: shared and member packs, worn equipment, board-object containers,
/// floor stacks, actor inventories, and town vault storage (including nested item containers).
/// </summary>
internal static class ItemPlaceResolver
{
    /// <summary>Whether an addressed item is with the active party, rather than a character elsewhere.</summary>
    public static bool IsPartyCarried(CampaignState state, EntityPlace place)
    {
        if (place.IsStash)
        {
            return place.PartyId == state.Characters.Id;
        }

        return place.CharacterId is string id && state.Party.Any(character => character.Id == id);
    }

    public static string SlotOfItem(RuleSet rules, Definition item)
    {
        if (item.Json.TryGetProperty("slot", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sEl.GetString()))
        {
            return sEl.GetString()!;
        }

        string kind = item.Json.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString()! : "gear";
        foreach (Definition slot in rules.OfType(DefinitionTypes.Slot))
        {
            if ((slot.Json.TryGetProperty("kinds", out JsonElement kinds) && kinds.ValueKind == JsonValueKind.Array
                    && kinds.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && string.Equals(e.GetString(), kind, StringComparison.OrdinalIgnoreCase)))
                || (slot.Json.TryGetProperty("accepts", out JsonElement acc) && acc.ValueKind == JsonValueKind.Array
                    && acc.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && string.Equals(e.GetString(), kind, StringComparison.OrdinalIgnoreCase))))
            {
                return slot.Id;
            }
        }

        return kind;
    }

    public static IEnumerable<EnumeratedItemCopy> EnumeratePack(Pack pack, string ownerId, string? memberName, bool shared = false)
    {
        IReadOnlyList<ItemCopy?> cells = pack.CopyCells;
        for (int cell = 0; cell < cells.Count; cell++)
        {
            if (cells[cell] is ItemCopy copy)
            {
                yield return new EnumeratedItemCopy(
                    shared ? EntityPlace.StashItem(ownerId, cell) : EntityPlace.PackItem(ownerId, cell),
                    copy,
                    DisplayCell: cell + 1,
                    DisplayMember: memberName,
                    DisplaySlot: null);
            }
        }
    }

    public static IEnumerable<EnumeratedItemCopy> EnumerateEquipment(RuleSet rules, Character member)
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
            int displaySlotPos = i < placements.Length && placements[i] is SlotPlacement placedPos ? placedPos.Position + 1 : pos + 1;
            yield return new EnumeratedItemCopy(
                EntityPlace.WornItem(member.Id, canonicalSlot, pos),
                copy,
                DisplayCell: null,
                DisplayMember: member.Name,
                DisplaySlot: displaySlot,
                EquipmentIndex: i,
                DisplaySlotPosition: displaySlotPos);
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
        int withdrawNumber = 1;
        for (int cell = 0; cell < cells.Count; cell++)
        {
            if (cells[cell] is ItemCopy copy)
            {
                yield return new EnumeratedItemCopy(
                    EntityPlace.VaultItem(cell),
                    copy,
                    DisplayCell: withdrawNumber++,
                    DisplayMember: null,
                    DisplaySlot: null);
            }
        }
    }

    public static IEnumerable<EnumeratedItemCopy> EnumerateNested(CampaignRunner runner, string containerPlaceKey)
    {
        ResolvedItemPlace? parent = TryResolve(runner, containerPlaceKey);
        if (parent is null || parent.Copy.Contents.Count == 0)
        {
            yield break;
        }

        for (int slot = 0; slot < parent.Copy.Contents.Count; slot++)
        {
            if (parent.Copy.Contents[slot] is ItemCopy child)
            {
                List<int> childPath = [.. parent.Place.ContainerPath, slot];
                EntityPlace childPlace = ChildPlaceOf(parent.Place, childPath);
                yield return new EnumeratedItemCopy(
                    childPlace,
                    child,
                    DisplayCell: slot + 1,
                    DisplayMember: parent.DisplayMember,
                    DisplaySlot: parent.DisplaySlot,
                    DisplaySlotPosition: parent.DisplaySlotPosition);
            }
        }
    }

    public static EntityPlace ChildPlaceOf(EntityPlace parent, IReadOnlyList<int> childPath) => parent.Kind switch
    {
        EntityPlaceKind.PackItem when parent.IsStash => EntityPlace.StashItem(parent.PartyId!, parent.Index, childPath),
        EntityPlaceKind.PackItem => EntityPlace.PackItem(parent.CharacterId!, parent.Index, childPath),
        EntityPlaceKind.WornItem => EntityPlace.WornItem(parent.CharacterId!, parent.Slot!, parent.SlotPosition, childPath),
        EntityPlaceKind.VaultItem => EntityPlace.VaultItem(parent.Index, childPath),
        EntityPlaceKind.ObjectItem => EntityPlace.ObjectItem(parent.AreaId!, parent.TargetId!, parent.Index, childPath),
        EntityPlaceKind.ActorItem => EntityPlace.ActorItem(parent.AreaId!, parent.TargetId!, parent.Index, childPath),
        EntityPlaceKind.FloorItem => EntityPlace.FloorItem(parent.AreaId!, parent.X, parent.Y, parent.Index, childPath),
        EntityPlaceKind.DroppedPickup => EntityPlace.DroppedPickup(parent.AreaId!, parent.TargetId!, childPath),
        EntityPlaceKind.CorpseItem => EntityPlace.CorpseItem(parent.AreaId!, parent.TargetId!, parent.Index, childPath),
        _ => parent,
    };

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

    public static ResolvedItemPlace? TryResolve(CampaignRunner runner, string? placeKey)
    {
        if (string.IsNullOrWhiteSpace(placeKey))
        {
            return null;
        }

        if (runner.Fights.ActiveCombatRunner is Combat.CombatRunner liveCombat
            && liveCombat.FindLiveCombatItem(placeKey) is (Combat.Combatant combatOwner, Combat.CombatItemCopy combatCopy))
        {
            EntityPlace syntheticPlace = combatCopy.IsSharedPack || combatOwner.Character is null
                ? EntityPlace.StashItem(runner.State.Characters.Id, combatCopy.SlotIndex)
                : EntityPlace.PackItem(combatOwner.Character.Id, combatCopy.SlotIndex);
            return new ResolvedItemPlace(
                syntheticPlace,
                combatCopy.Copy,
                Read: () => combatCopy.Consumed ? null : combatCopy.Copy,
                Take: () => liveCombat.MarkCombatItemConsumed(combatOwner, combatCopy),
                Replace: updated => liveCombat.UpdateLiveCombatItem(combatOwner, combatCopy, updated),
                HolderLabel: combatCopy.IsSharedPack ? "pack" : $"{combatOwner.DisplayName}'s pack",
                SourceKind: "combat",
                SourceId: combatCopy.Key,
                SourceOwner: combatOwner.DisplayName,
                TheftPolicy: "free",
                OnTheft: null,
                DisplayCell: combatCopy.SlotIndex + 1,
                DisplayMember: combatCopy.IsSharedPack ? null : combatOwner.DisplayName,
                DisplaySlot: combatCopy.IsEquipped ? SlotOfItem(runner.Rules, combatCopy.Item) : null);
        }

        return EntityPlace.TryParse(placeKey, out EntityPlace? parsed) && parsed is not null
            ? TryResolve(runner, parsed)
            : null;
    }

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
                if (place.IsStash && place.PartyId == state.Characters.Id)
                {
                    pack = state.Inventory;
                    label = "pack";
                }
                else if (!place.IsStash && place.CharacterId is string id && state.Characters.AllCharacters.Find(id) is Character member)
                {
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
                    runner,
                    place,
                    rootCopy,
                    readRoot: () => cell < pack.CopyCells.Count ? pack.CopyAt(cell) : null,
                    takeRootWithUndo: () =>
                    {
                        ItemCopy? removed = cell < pack.CopyCells.Count ? pack.CopyAt(cell) : null;
                        pack.RemoveAt(cell);
                        DirtySystemicClock(runner);
                        return () =>
                        {
                            if (removed is not null)
                            {
                                pack.Put(cell, removed);
                                DirtySystemicClock(runner);
                            }
                        };
                    },
                    replaceRoot: updated =>
                    {
                        pack.Put(cell, updated);
                        DirtySystemicClock(runner);
                    },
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
                if (place.CharacterId is not string id || state.Characters.AllCharacters.Find(id) is not Character member || string.IsNullOrEmpty(place.Slot))
                {
                    return null;
                }

                int eqIndex = FindEquipmentIndex(runner.Rules, member, place.Slot, place.SlotPosition);
                if (eqIndex < 0 || eqIndex >= member.Equipment.Count)
                {
                    return null;
                }

                ItemCopy rootCopy = member.Equipment.CopyAt(eqIndex);
                SlotPlacement?[] placements = EquipmentSlots.Place(runner.Rules, member.Equipment);
                string displaySlot = eqIndex < placements.Length && placements[eqIndex] is SlotPlacement placed ? placed.Slot.Id : place.Slot;
                int displaySlotPos = eqIndex < placements.Length && placements[eqIndex] is SlotPlacement placedPos ? placedPos.Position + 1 : place.SlotPosition + 1;
                return WrapNested(
                    runner,
                    place,
                    rootCopy,
                    readRoot: () =>
                    {
                        int cur = FindEquipmentIndex(runner.Rules, member, place.Slot, place.SlotPosition);
                        return cur >= 0 && cur < member.Equipment.Count ? member.Equipment.CopyAt(cur) : null;
                    },
                    takeRootWithUndo: () =>
                    {
                        int cur = FindEquipmentIndex(runner.Rules, member, place.Slot, place.SlotPosition);
                        if (cur < 0 || cur >= member.Equipment.Count)
                        {
                            return static () => { };
                        }

                        ItemCopy removed = member.Equipment.CopyAt(cur);
                        member.Equipment.RemoveAt(cur);
                        DirtySystemicClock(runner);
                        return () =>
                        {
                            member.Equipment.Insert(Math.Min(cur, member.Equipment.Count), removed);
                            DirtySystemicClock(runner);
                        };
                    },
                    replaceRoot: updated =>
                    {
                        int cur = FindEquipmentIndex(runner.Rules, member, place.Slot, place.SlotPosition);
                        if (cur >= 0 && cur < member.Equipment.Count)
                        {
                            member.Equipment.SetCopy(cur, updated);
                            DirtySystemicClock(runner);
                        }
                    },
                    holderLabel: $"{member.Name}'s {displaySlot}",
                    sourceKind: "worn",
                    sourceId: $"{member.Name}:{displaySlot}",
                    sourceOwner: "party",
                    theftPolicy: "allow",
                    onTheft: null,
                    displayCell: null,
                    displayMember: member.Name,
                    displaySlot: place.ContainerPath.Count == 0 ? displaySlot : null,
                    displaySlotPosition: place.ContainerPath.Count == 0 ? displaySlotPos : null);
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

                int withdrawSlot = 0;
                for (int c = 0; c <= cell; c++)
                {
                    if (vault.Stored.CopyAt(c) is not null)
                    {
                        withdrawSlot++;
                    }
                }

                return WrapNested(
                    runner,
                    place,
                    rootCopy,
                    readRoot: () => cell < vault.Stored.CopyCells.Count ? vault.Stored.CopyAt(cell) : null,
                    takeRootWithUndo: () =>
                    {
                        ItemCopy? removed = cell < vault.Stored.CopyCells.Count ? vault.Stored.CopyAt(cell) : null;
                        vault.Stored.RemoveAt(cell);
                        DirtySystemicClock(runner);
                        return () =>
                        {
                            if (removed is not null)
                            {
                                vault.Stored.Put(cell, removed);
                                DirtySystemicClock(runner);
                            }
                        };
                    },
                    replaceRoot: updated =>
                    {
                        vault.Stored.Put(cell, updated);
                        DirtySystemicClock(runner);
                    },
                    holderLabel: "vault",
                    sourceKind: "vault",
                    sourceId: "vault",
                    sourceOwner: "party",
                    theftPolicy: "allow",
                    onTheft: null,
                    displayCell: place.ContainerPath.Count == 0 ? withdrawSlot : null,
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
                    runner,
                    place,
                    rootCopy,
                    readRoot: () => idx < contents.Count ? contents[idx] : null,
                    takeRootWithUndo: () =>
                    {
                        if (idx >= contents.Count)
                        {
                            return static () => { };
                        }

                        ItemCopy removed = contents[idx];
                        contents.RemoveAt(idx);
                        DirtySystemicClock(runner);
                        return () =>
                        {
                            contents.Insert(Math.Min(idx, contents.Count), removed);
                            DirtySystemicClock(runner);
                        };
                    },
                    replaceRoot: updated =>
                    {
                        if (idx < contents.Count)
                        {
                            contents[idx] = updated;
                            DirtySystemicClock(runner);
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
                    runner,
                    place,
                    rootCopy,
                    readRoot: () => idx < contents.Count ? contents[idx] : null,
                    takeRootWithUndo: () =>
                    {
                        if (idx >= contents.Count)
                        {
                            return static () => { };
                        }

                        ItemCopy removed = contents[idx];
                        contents.RemoveAt(idx);
                        DirtySystemicClock(runner);
                        return () =>
                        {
                            contents.Insert(Math.Min(idx, contents.Count), removed);
                            DirtySystemicClock(runner);
                        };
                    },
                    replaceRoot: updated =>
                    {
                        if (idx < contents.Count)
                        {
                            contents[idx] = updated;
                            DirtySystemicClock(runner);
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
                    runner,
                    place,
                    stack.Copy,
                    readRoot: () =>
                    {
                        int cur = FindFloorRawIndex(state.Features.FloorItems, area, place.X, place.Y, place.Index);
                        return cur >= 0 ? state.Features.FloorItems[cur].Copy : null;
                    },
                    takeRootWithUndo: () =>
                    {
                        int cur = FindFloorRawIndex(state.Features.FloorItems, area, place.X, place.Y, place.Index);
                        if (cur < 0)
                        {
                            return static () => { };
                        }

                        FloorItem current = state.Features.FloorItems[cur];
                        if (current.Count > 1)
                        {
                            current.Count--;
                            DirtySystemicClock(runner);
                            return () =>
                            {
                                current.Count++;
                                DirtySystemicClock(runner);
                            };
                        }

                        state.Features.FloorItems.RemoveAt(cur);
                        DirtySystemicClock(runner);
                        return () =>
                        {
                            state.Features.FloorItems.Insert(Math.Min(cur, state.Features.FloorItems.Count), current);
                            DirtySystemicClock(runner);
                        };
                    },
                    replaceRoot: updated =>
                    {
                        int cur = FindFloorRawIndex(state.Features.FloorItems, area, place.X, place.Y, place.Index);
                        if (cur >= 0)
                        {
                            FloorItem current = state.Features.FloorItems[cur];
                            if (current.Count > 1)
                            {
                                // Keep the addressed index in place for the mutated copy and append the untouched
                                // sibling so pre-existing cell indices on the same tile remain valid.
                                state.Features.FloorItems[cur] = new FloorItem
                                {
                                    Area = current.Area,
                                    X = current.X,
                                    Y = current.Y,
                                    WorldX = current.WorldX,
                                    WorldY = current.WorldY,
                                    WorldZ = current.WorldZ,
                                    Copy = updated,
                                    Count = 1,
                                };
                                state.Features.FloorItems.Add(new FloorItem
                                {
                                    Area = current.Area,
                                    X = current.X,
                                    Y = current.Y,
                                    WorldX = current.WorldX,
                                    WorldY = current.WorldY,
                                    WorldZ = current.WorldZ,
                                    Copy = current.Copy,
                                    Count = current.Count - 1,
                                });
                            }
                            else
                            {
                                state.Features.FloorItems[cur] = new FloorItem
                                {
                                    Area = current.Area,
                                    X = current.X,
                                    Y = current.Y,
                                    WorldX = current.WorldX,
                                    WorldY = current.WorldY,
                                    WorldZ = current.WorldZ,
                                    Copy = updated,
                                    Count = 1,
                                };
                            }

                            DirtySystemicClock(runner);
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

            case EntityPlaceKind.DroppedPickup:
            {
                if (string.IsNullOrEmpty(place.AreaId) || string.IsNullOrEmpty(place.TargetId)
                    || WorldInteractionDomain.Find(state.Domains) is not WorldInteractionState wiState)
                {
                    return null;
                }

                DroppedPickup? initial = wiState.DroppedPickups.FirstOrDefault(p =>
                    string.Equals(p.AreaId, place.AreaId, StringComparison.Ordinal)
                    && string.Equals(p.Id, place.TargetId, StringComparison.Ordinal));
                if (initial is null)
                {
                    return null;
                }

                return WrapNested(
                    runner,
                    place,
                    initial.Copy,
                    readRoot: () => wiState.DroppedPickups.FirstOrDefault(p =>
                        string.Equals(p.AreaId, place.AreaId, StringComparison.Ordinal)
                        && string.Equals(p.Id, place.TargetId, StringComparison.Ordinal))?.Copy,
                    takeRootWithUndo: () =>
                    {
                        int cur = wiState.DroppedPickups.FindIndex(p =>
                            string.Equals(p.AreaId, place.AreaId, StringComparison.Ordinal)
                            && string.Equals(p.Id, place.TargetId, StringComparison.Ordinal));
                        if (cur < 0)
                        {
                            return static () => { };
                        }

                        DroppedPickup removed = wiState.DroppedPickups[cur];
                        wiState.DroppedPickups.RemoveAt(cur);
                        DirtySystemicClock(runner);
                        return () =>
                        {
                            wiState.DroppedPickups.Insert(Math.Min(cur, wiState.DroppedPickups.Count), removed);
                            DirtySystemicClock(runner);
                        };
                    },
                    replaceRoot: updated =>
                    {
                        DroppedPickup? live = wiState.DroppedPickups.FirstOrDefault(p =>
                            string.Equals(p.AreaId, place.AreaId, StringComparison.Ordinal)
                            && string.Equals(p.Id, place.TargetId, StringComparison.Ordinal));
                        if (live is not null)
                        {
                            live.Copy = updated;
                            DirtySystemicClock(runner);
                        }
                    },
                    holderLabel: $"pickup ({initial.Id})",
                    sourceKind: "pickup",
                    sourceId: initial.Id,
                    sourceOwner: initial.Owner ?? "none",
                    theftPolicy: "allow",
                    onTheft: null,
                    displayCell: null,
                    displayMember: null,
                    displaySlot: null);
            }

            case EntityPlaceKind.CorpseItem:
            {
                if (string.IsNullOrEmpty(place.AreaId) || string.IsNullOrEmpty(place.TargetId)
                    || Domains.Tactics.TacticsDomain.Find(state.Domains) is not Domains.Tactics.TacticsState tactics)
                {
                    return null;
                }

                Domains.Tactics.TacticalCorpse? corpse = tactics.Corpses.FirstOrDefault(c =>
                    string.Equals(c.Area, place.AreaId, StringComparison.Ordinal)
                    && string.Equals(c.Id, place.TargetId, StringComparison.Ordinal));
                if (corpse is null || place.Index < 0 || place.Index >= corpse.Items.Count)
                {
                    return null;
                }

                return WrapNested(
                    runner,
                    place,
                    corpse.Items[place.Index],
                    readRoot: () => place.Index >= 0 && place.Index < corpse.Items.Count ? corpse.Items[place.Index] : null,
                    takeRootWithUndo: () =>
                    {
                        if (place.Index < 0 || place.Index >= corpse.Items.Count)
                        {
                            return static () => { };
                        }

                        int idx = place.Index;
                        ItemCopy removed = corpse.Items[idx];
                        corpse.Items.RemoveAt(idx);
                        DirtySystemicClock(runner);
                        return () =>
                        {
                            corpse.Items.Insert(Math.Min(idx, corpse.Items.Count), removed);
                            DirtySystemicClock(runner);
                        };
                    },
                    replaceRoot: updated =>
                    {
                        if (place.Index >= 0 && place.Index < corpse.Items.Count)
                        {
                            corpse.Items[place.Index] = updated;
                            DirtySystemicClock(runner);
                        }
                    },
                    holderLabel: $"{corpse.Name}'s corpse",
                    sourceKind: "corpse",
                    sourceId: corpse.Id,
                    sourceOwner: "none",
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

    private static void DirtySystemicClock(CampaignRunner runner)
    {
        runner.State.Domains.Find(Domains.Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
    }

    private static ResolvedItemPlace? WrapNested(
        CampaignRunner runner,
        EntityPlace place,
        ItemCopy rootCopy,
        Func<ItemCopy?> readRoot,
        Func<Action> takeRootWithUndo,
        Action<ItemCopy> replaceRoot,
        string holderLabel,
        string sourceKind,
        string sourceId,
        string sourceOwner,
        string theftPolicy,
        Definition? onTheft,
        int? displayCell,
        string? displayMember,
        string? displaySlot,
        int? displaySlotPosition = null)
    {
        if (place.ContainerPath.Count == 0)
        {
            return new ResolvedItemPlace(
                place,
                rootCopy,
                readRoot,
                () => takeRootWithUndo(),
                replaceRoot,
                holderLabel,
                sourceKind,
                sourceId,
                sourceOwner,
                theftPolicy,
                onTheft,
                displayCell,
                displayMember,
                displaySlot,
                displaySlotPosition,
                TakeWithUndo: takeRootWithUndo);
        }

        ItemCopy? target = FollowPath(rootCopy, place.ContainerPath);
        if (target is null)
        {
            return null;
        }

        IReadOnlyList<int> path = place.ContainerPath;
        int nestedDisplayCell = path[^1] + 1;
        Action TakeNestedWithUndo()
        {
            if (readRoot() is not ItemCopy previousRoot)
            {
                return static () => { };
            }

            replaceRoot(ReplaceAtPath(previousRoot, path, 0, null));
            DirtySystemicClock(runner);
            return () =>
            {
                replaceRoot(previousRoot);
                DirtySystemicClock(runner);
            };
        }

        return new ResolvedItemPlace(
            place,
            target,
            Read: () => readRoot() is ItemCopy r ? FollowPath(r, path) : null,
            Take: () => TakeNestedWithUndo(),
            Replace: updated =>
            {
                if (readRoot() is ItemCopy r)
                {
                    replaceRoot(ReplaceAtPath(r, path, 0, updated));
                    DirtySystemicClock(runner);
                }
            },
            HolderLabel: holderLabel,
            SourceKind: sourceKind,
            SourceId: sourceId,
            SourceOwner: sourceOwner,
            TheftPolicy: theftPolicy,
            OnTheft: onTheft,
            DisplayCell: nestedDisplayCell,
            DisplayMember: displayMember,
            DisplaySlot: null,
            DisplaySlotPosition: null,
            TakeWithUndo: TakeNestedWithUndo);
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
