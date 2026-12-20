using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Systemic;

/// <summary>Live resolved view of one entity holder addressed by an <see cref="EntityPlace"/>.</summary>
public sealed class ResolvedEntity
{
    public required EntityPlace Place { get; init; }

    public required string Name { get; init; }

    public required string Kind { get; init; }

    public string? DefinitionId { get; init; }

    public string? LocalId { get; init; }

    public Definition? Definition { get; init; }

    public Character? Character { get; init; }

    public Creature? Creature { get; init; }

    public ItemCopy? ItemCopy { get; init; }

    public WorldObjectState? ObjectState { get; init; }

    public JsonElement? ObjectJson { get; init; }

    public required HashSet<string> Tags { get; init; }

    public required ConditionSet Conditions { get; init; }

    public string? AreaId { get; init; }

    public int? X { get; init; }

    public int? Y { get; init; }

    public double? WorldX { get; init; }

    public double? WorldY { get; init; }

    public double? WorldZ { get; init; }

    /// <summary>Writes back mutated conditions (required for immutable <see cref="Characters.ItemCopy"/> holders).</summary>
    public Action<ConditionSet>? CommitConditions { get; init; }

    /// <summary>Updates the underlying <see cref="Characters.ItemCopy"/> in place (pack, worn equipment, container, or floor).</summary>
    public Func<Func<ItemCopy, ItemCopy>, bool>? UpdateItemCopy { get; init; }

    /// <summary>Replaces this item or transforms this object into <paramref name="targetDefId"/>.</summary>
    public Func<string, bool>? TransformInto { get; init; }
}

/// <summary>
/// Unified stimulus delivery, condition lifecycle, material threshold-band / accumulation
/// evaluation, condition-owned lighting, and cross-area clock advancement over <see cref="EntityPlace"/>.
/// </summary>
public static class StimulusEngine
{
    /// <summary>Resolves <paramref name="place"/> to its live holder, or null if no longer present.</summary>
    public static ResolvedEntity? Resolve(CampaignRunner runner, EntityPlace place)
    {
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;

        switch (place.Kind)
        {
            case EntityPlaceKind.PartyMember:
            {
                if (place.MemberIndex < 0 || place.MemberIndex >= state.Party.Count)
                {
                    return null;
                }

                Character member = state.Party[place.MemberIndex];
                Creature creature = member.ToLiveCreature(member.Name);
                HashSet<string> tags = CollectCreatureTags(creature);
                return new ResolvedEntity
                {
                    Place = place,
                    Name = member.Name,
                    Kind = "party",
                    LocalId = (place.MemberIndex + 1).ToString(),
                    Character = member,
                    Creature = creature,
                    Tags = tags,
                    Conditions = member.ActiveConditions,
                    AreaId = state.Area.QualifiedId,
                    X = state.X,
                    Y = state.Y,
                };
            }

            case EntityPlaceKind.WornItem:
            {
                if (place.MemberIndex < 0 || place.MemberIndex >= state.Party.Count)
                {
                    return null;
                }

                Character member = state.Party[place.MemberIndex];
                int equipIdx = FindWornEquipIndex(rules, member, place.Slot!, place.SlotPosition);
                if (equipIdx < 0)
                {
                    return null;
                }

                ItemCopy root = member.Equipment.CopyAt(equipIdx);
                ItemCopy? leaf = FollowContainerPath(root, place.ContainerPath);
                if (leaf is null)
                {
                    return null;
                }

                ConditionSet condSet = leaf.CopyConditionSet();
                return new ResolvedEntity
                {
                    Place = place,
                    Name = leaf.DisplayName,
                    Kind = "item",
                    DefinitionId = leaf.Item.QualifiedId,
                    LocalId = leaf.Item.Id,
                    Definition = leaf.Item,
                    ItemCopy = leaf,
                    Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
                    Conditions = condSet,
                    AreaId = state.Area.QualifiedId,
                    X = state.X,
                    Y = state.Y,
                    CommitConditions = updated =>
                    {
                        ItemCopy currentRoot = member.Equipment.CopyAt(equipIdx);
                        ItemCopy replaced = ReplaceAtContainerPath(currentRoot, place.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                        member.Equipment.SetCopy(equipIdx, replaced);
                    },
                    UpdateItemCopy = updater =>
                    {
                        ItemCopy currentRoot = member.Equipment.CopyAt(equipIdx);
                        ItemCopy replaced = ReplaceAtContainerPath(currentRoot, place.ContainerPath, updater);
                        member.Equipment.SetCopy(equipIdx, replaced);
                        return true;
                    },
                    TransformInto = targetId =>
                    {
                        if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem)
                        {
                            return false;
                        }

                        ItemCopy currentRoot = member.Equipment.CopyAt(equipIdx);
                        ItemCopy replaced = ReplaceAtContainerPath(currentRoot, place.ContainerPath, _ => ItemCopy.Default(nextItem));
                        member.Equipment.SetCopy(equipIdx, replaced);
                        return true;
                    },
                };
            }

            case EntityPlaceKind.PackItem:
            {
                Pack? pack = place.MemberIndex < 0
                    ? state.Inventory
                    : (place.MemberIndex < state.Party.Count ? state.Party[place.MemberIndex].Pack : null);
                if (pack is null)
                {
                    return null;
                }

                ItemCopy? root = pack.CopyAt(place.Index);
                if (root is null)
                {
                    return null;
                }

                ItemCopy? leaf = FollowContainerPath(root, place.ContainerPath);
                if (leaf is null)
                {
                    return null;
                }

                ConditionSet condSet = leaf.CopyConditionSet();
                return new ResolvedEntity
                {
                    Place = place,
                    Name = leaf.DisplayName,
                    Kind = "item",
                    DefinitionId = leaf.Item.QualifiedId,
                    LocalId = leaf.Item.Id,
                    Definition = leaf.Item,
                    ItemCopy = leaf,
                    Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
                    Conditions = condSet,
                    AreaId = state.Area.QualifiedId,
                    X = state.X,
                    Y = state.Y,
                    CommitConditions = updated =>
                    {
                        if (pack.CopyAt(place.Index) is ItemCopy currentRoot)
                        {
                            ItemCopy replaced = ReplaceAtContainerPath(currentRoot, place.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                            pack.Put(place.Index, replaced);
                        }
                    },
                    UpdateItemCopy = updater =>
                    {
                        if (pack.CopyAt(place.Index) is not ItemCopy currentRoot)
                        {
                            return false;
                        }

                        ItemCopy replaced = ReplaceAtContainerPath(currentRoot, place.ContainerPath, updater);
                        pack.Put(place.Index, replaced);
                        return true;
                    },
                    TransformInto = targetId =>
                    {
                        if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem || pack.CopyAt(place.Index) is not ItemCopy currentRoot)
                        {
                            return false;
                        }

                        ItemCopy replaced = ReplaceAtContainerPath(currentRoot, place.ContainerPath, _ => ItemCopy.Default(nextItem));
                        pack.Put(place.Index, replaced);
                        return true;
                    },
                };
            }

            case EntityPlaceKind.AreaObject:
            {
                if (place.AreaId is null || place.TargetId is null
                    || rules.Find(DefinitionTypes.Area, place.AreaId, out _) is not Definition area
                    || !TryFindAreaObject(area, place.TargetId, out JsonElement objJson))
                {
                    return null;
                }

                string key = ObjectKey(area.QualifiedId, place.TargetId);
                WorldObjectState objState = GetOrCreateObjectState(state, area, place.TargetId, objJson, rules);
                if (objState.Removed)
                {
                    return null;
                }

                int ox = objState.X ?? objJson.GetProperty("at")[0].GetInt32();
                int oy = objState.Y ?? objJson.GetProperty("at")[1].GetInt32();
                string name = objJson.GetProperty("name").GetString()!;
                HashSet<string> tags = SystemicDefinitions.ReadTags(objJson);
                Definition? transformedDef = null;
                if (!string.IsNullOrWhiteSpace(objState.TransformedTo))
                {
                    if (rules.Find(DefinitionTypes.Item, objState.TransformedTo, out _, area.Module) is Definition trItem)
                    {
                        transformedDef = trItem;
                        name = trItem.Name;
                        tags = SystemicDefinitions.ReadTags(trItem.Json);
                    }
                    else if (TryFindAreaObject(area, objState.TransformedTo, out JsonElement trObj))
                    {
                        name = trObj.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                            ? nEl.GetString()!
                            : objState.TransformedTo;
                        tags = SystemicDefinitions.ReadTags(trObj);
                    }
                    else
                    {
                        // Unknown transform target still drops the original object's tags so it no longer acts as original fuel.
                        name = objState.TransformedTo;
                        tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }
                }

                return new ResolvedEntity
                {
                    Place = place,
                    Name = name,
                    Kind = "object",
                    DefinitionId = key,
                    LocalId = place.TargetId,
                    Definition = transformedDef,
                    ObjectState = objState,
                    ObjectJson = objJson,
                    Tags = tags,
                    Conditions = objState.ActiveConditions,
                    AreaId = area.QualifiedId,
                    X = ox,
                    Y = oy,
                    CommitConditions = _ => SyncConditionLighting(objState),
                    TransformInto = targetId =>
                    {
                        objState.TransformedTo = targetId;
                        objState.ActiveConditions.Clear();
                        SyncConditionLighting(objState);
                        return true;
                    },
                };
            }

            case EntityPlaceKind.ObjectItem:
            {
                if (place.AreaId is null || place.TargetId is null
                    || rules.Find(DefinitionTypes.Area, place.AreaId, out _) is not Definition area
                    || !TryFindAreaObject(area, place.TargetId, out JsonElement objJson))
                {
                    return null;
                }

                WorldObjectState objState = GetOrCreateObjectState(state, area, place.TargetId, objJson, rules);
                if (objState.Removed || objState.Contents is null || place.Index < 0 || place.Index >= objState.Contents.Count)
                {
                    return null;
                }

                ItemCopy root = objState.Contents[place.Index];
                ItemCopy? leaf = FollowContainerPath(root, place.ContainerPath);
                if (leaf is null)
                {
                    return null;
                }

                int ox = objState.X ?? objJson.GetProperty("at")[0].GetInt32();
                int oy = objState.Y ?? objJson.GetProperty("at")[1].GetInt32();
                ConditionSet condSet = leaf.CopyConditionSet();
                return new ResolvedEntity
                {
                    Place = place,
                    Name = leaf.DisplayName,
                    Kind = "item",
                    DefinitionId = leaf.Item.QualifiedId,
                    LocalId = leaf.Item.Id,
                    Definition = leaf.Item,
                    ItemCopy = leaf,
                    ObjectState = objState,
                    Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
                    Conditions = condSet,
                    AreaId = area.QualifiedId,
                    X = ox,
                    Y = oy,
                    CommitConditions = updated =>
                    {
                        if (objState.Contents is not null && place.Index >= 0 && place.Index < objState.Contents.Count)
                        {
                            ItemCopy currentRoot = objState.Contents[place.Index];
                            objState.Contents[place.Index] = ReplaceAtContainerPath(currentRoot, place.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                        }
                    },
                    UpdateItemCopy = updater =>
                    {
                        if (objState.Contents is null || place.Index < 0 || place.Index >= objState.Contents.Count)
                        {
                            return false;
                        }

                        ItemCopy currentRoot = objState.Contents[place.Index];
                        objState.Contents[place.Index] = ReplaceAtContainerPath(currentRoot, place.ContainerPath, updater);
                        return true;
                    },
                    TransformInto = targetId =>
                    {
                        if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem
                            || objState.Contents is null || place.Index < 0 || place.Index >= objState.Contents.Count)
                        {
                            return false;
                        }

                        ItemCopy currentRoot = objState.Contents[place.Index];
                        objState.Contents[place.Index] = ReplaceAtContainerPath(currentRoot, place.ContainerPath, _ => ItemCopy.Default(nextItem));
                        return true;
                    },
                };
            }

            case EntityPlaceKind.FloorItem:
            {
                if (place.AreaId is null)
                {
                    return null;
                }

                List<int> matchingIndices = [];
                for (int i = 0; i < state.Features.FloorItems.Count; i++)
                {
                    FloorItem fi = state.Features.FloorItems[i];
                    if (fi.Area.QualifiedId == place.AreaId && fi.X == place.X && fi.Y == place.Y)
                    {
                        matchingIndices.Add(i);
                    }
                }

                if (place.Index < 0 || place.Index >= matchingIndices.Count)
                {
                    return null;
                }

                int globalIndex = matchingIndices[place.Index];
                FloorItem stack = state.Features.FloorItems[globalIndex];
                ItemCopy? leaf = FollowContainerPath(stack.Copy, place.ContainerPath);
                if (leaf is null)
                {
                    return null;
                }

                ConditionSet condSet = leaf.CopyConditionSet();
                return new ResolvedEntity
                {
                    Place = place,
                    Name = leaf.DisplayName,
                    Kind = "item",
                    DefinitionId = leaf.Item.QualifiedId,
                    LocalId = leaf.Item.Id,
                    Definition = leaf.Item,
                    ItemCopy = leaf,
                    Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
                    Conditions = condSet,
                    AreaId = place.AreaId,
                    X = place.X,
                    Y = place.Y,
                    WorldX = stack.WorldX,
                    WorldY = stack.WorldY,
                    WorldZ = stack.WorldZ,
                    CommitConditions = updated =>
                    {
                        WriteFloorCopy(state, place, leafCopy => leafCopy.WithConditions(updated));
                    },
                    UpdateItemCopy = updater => WriteFloorCopy(state, place, updater),
                    TransformInto = targetId =>
                    {
                        if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem)
                        {
                            return false;
                        }

                        return WriteFloorCopy(state, place, _ => ItemCopy.Default(nextItem));
                    },
                };
            }

            case EntityPlaceKind.AreaActor:
            {
                if (place.AreaId is null || place.TargetId is null
                    || rules.Find(DefinitionTypes.Area, place.AreaId, out _) is not Definition area)
                {
                    return null;
                }

                ActiveActor? liveActor = runner.Actors.InArea(area)
                    .FirstOrDefault(a => string.Equals(a.Id, place.TargetId, StringComparison.OrdinalIgnoreCase));
                string resolvedId;
                string name;
                int ax;
                int ay;
                HashSet<string> tags;
                if (liveActor is not null)
                {
                    resolvedId = liveActor.Id;
                    name = liveActor.Name;
                    ax = liveActor.X;
                    ay = liveActor.Y;
                    tags = new HashSet<string>(liveActor.Tags ?? [], StringComparer.OrdinalIgnoreCase);
                }
                else if (TryFindAreaActor(area, place.TargetId, out JsonElement actorJson))
                {
                    resolvedId = actorJson.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString()! : place.TargetId;
                    name = actorJson.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString()! : resolvedId;
                    ax = actorJson.TryGetProperty("at", out JsonElement atEl) && atEl.GetArrayLength() >= 2 ? atEl[0].GetInt32() : 0;
                    ay = actorJson.TryGetProperty("at", out JsonElement atEl2) && atEl2.GetArrayLength() >= 2 ? atEl2[1].GetInt32() : 0;
                    tags = new HashSet<string>(runner.Actors.TagsOf(area, resolvedId), StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    return null;
                }

                string key = ObjectKey(area.QualifiedId, resolvedId);
                if (!state.Features.ActorConditions.TryGetValue(key, out ConditionSet? conds))
                {
                    conds = new ConditionSet();
                    state.Features.ActorConditions[key] = conds;
                }

                return new ResolvedEntity
                {
                    Place = place,
                    Name = name,
                    Kind = "actor",
                    DefinitionId = key,
                    LocalId = resolvedId,
                    Tags = tags,
                    Conditions = conds,
                    AreaId = area.QualifiedId,
                    X = ax,
                    Y = ay,
                };
            }

            case EntityPlaceKind.Tile:
            {
                if (place.AreaId is null || rules.Find(DefinitionTypes.Area, place.AreaId, out _) is not Definition area)
                {
                    return null;
                }

                (string tileName, HashSet<string> tileTags, bool inBounds) = ReadTileInfo(rules, area, place.X, place.Y);
                if (!inBounds)
                {
                    return null;
                }

                string key = TileKey(area.QualifiedId, place.X, place.Y);
                if (!state.Features.TileConditions.TryGetValue(key, out ConditionSet? conds))
                {
                    conds = new ConditionSet();
                    state.Features.TileConditions[key] = conds;
                }

                return new ResolvedEntity
                {
                    Place = place,
                    Name = $"{tileName} [{place.X}, {place.Y}]",
                    Kind = "tile",
                    DefinitionId = key,
                    LocalId = $"{place.X},{place.Y}",
                    Tags = tileTags,
                    Conditions = conds,
                    AreaId = area.QualifiedId,
                    X = place.X,
                    Y = place.Y,
                    CommitConditions = updated =>
                    {
                        if (updated.Count == 0)
                        {
                            state.Features.TileConditions.Remove(key);
                        }
                    },
                };
            }

            case EntityPlaceKind.VaultItem:
            {
                VaultState? vault = state.Domains.Find(VaultDomain.Section);
                if (vault is null || place.Index < 0 || place.Index >= vault.Stored.CopyCells.Count
                    || vault.Stored.CopyAt(place.Index) is not ItemCopy root)
                {
                    return null;
                }

                ItemCopy? leaf = FollowContainerPath(root, place.ContainerPath);
                if (leaf is null)
                {
                    return null;
                }

                ConditionSet condSet = leaf.CopyConditionSet();
                return new ResolvedEntity
                {
                    Place = place,
                    Name = leaf.DisplayName,
                    Kind = "item",
                    DefinitionId = leaf.Item.QualifiedId,
                    LocalId = leaf.Item.Id,
                    Definition = leaf.Item,
                    ItemCopy = leaf,
                    Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
                    Conditions = condSet,
                    CommitConditions = updated =>
                    {
                        if (place.Index < vault.Stored.CopyCells.Count && vault.Stored.CopyAt(place.Index) is ItemCopy currentRoot)
                        {
                            ItemCopy replaced = ReplaceAtContainerPath(currentRoot, place.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                            vault.Stored.Put(place.Index, replaced);
                        }
                    },
                    UpdateItemCopy = updater =>
                    {
                        if (place.Index >= vault.Stored.CopyCells.Count || vault.Stored.CopyAt(place.Index) is not ItemCopy currentRoot)
                        {
                            return false;
                        }

                        ItemCopy replaced = ReplaceAtContainerPath(currentRoot, place.ContainerPath, updater);
                        vault.Stored.Put(place.Index, replaced);
                        return true;
                    },
                    TransformInto = targetId =>
                    {
                        if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem
                            || place.Index >= vault.Stored.CopyCells.Count
                            || vault.Stored.CopyAt(place.Index) is not ItemCopy currentRoot)
                        {
                            return false;
                        }

                        ItemCopy replaced = ReplaceAtContainerPath(currentRoot, place.ContainerPath, _ => ItemCopy.Default(nextItem));
                        vault.Stored.Put(place.Index, replaced);
                        return true;
                    },
                };
            }

            case EntityPlaceKind.ActorItem:
            {
                if (place.AreaId is null || place.TargetId is null
                    || rules.Find(DefinitionTypes.Area, place.AreaId, out _) is not Definition area)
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

                ItemCopy root = contents[place.Index];
                ItemCopy? leaf = FollowContainerPath(root, place.ContainerPath);
                if (leaf is null)
                {
                    return null;
                }

                ActiveActor? liveActor = runner.Actors.InArea(area)
                    .FirstOrDefault(a => string.Equals(a.Id, place.TargetId, StringComparison.OrdinalIgnoreCase));
                int? ax = liveActor?.X;
                int? ay = liveActor?.Y;
                if (ax is null && TryFindAreaActor(area, place.TargetId, out JsonElement actorJson)
                    && actorJson.TryGetProperty("at", out JsonElement atEl) && atEl.GetArrayLength() >= 2)
                {
                    ax = atEl[0].GetInt32();
                    ay = atEl[1].GetInt32();
                }

                ConditionSet condSet = leaf.CopyConditionSet();
                return new ResolvedEntity
                {
                    Place = place,
                    Name = leaf.DisplayName,
                    Kind = "item",
                    DefinitionId = leaf.Item.QualifiedId,
                    LocalId = leaf.Item.Id,
                    Definition = leaf.Item,
                    ItemCopy = leaf,
                    Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
                    Conditions = condSet,
                    AreaId = area.QualifiedId,
                    X = ax,
                    Y = ay,
                    CommitConditions = updated =>
                    {
                        if (place.Index < contents.Count)
                        {
                            ItemCopy currentRoot = contents[place.Index];
                            contents[place.Index] = ReplaceAtContainerPath(currentRoot, place.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                        }
                    },
                    UpdateItemCopy = updater =>
                    {
                        if (place.Index >= contents.Count)
                        {
                            return false;
                        }

                        ItemCopy currentRoot = contents[place.Index];
                        contents[place.Index] = ReplaceAtContainerPath(currentRoot, place.ContainerPath, updater);
                        return true;
                    },
                    TransformInto = targetId =>
                    {
                        if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem || place.Index >= contents.Count)
                        {
                            return false;
                        }

                        ItemCopy currentRoot = contents[place.Index];
                        contents[place.Index] = ReplaceAtContainerPath(currentRoot, place.ContainerPath, _ => ItemCopy.Default(nextItem));
                        return true;
                    },
                };
            }

            default:
                return null;
        }
    }

    /// <summary>Rebuilds the derived cross-area due-time index from every live holder in the campaign.</summary>
    public static void RebuildIndex(CampaignRunner runner, ConditionClockIndex index)
    {
        index.MarkDirty();
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;

        // 1. Party members, worn items, and member packs.
        for (int i = 0; i < state.Party.Count; i++)
        {
            Character member = state.Party[i];
            index.Update(EntityPlace.PartyMember(i), member.ActiveConditions);
            IndexWornItems(rules, member, i, index);
            IndexPackItems(member.Pack, i, index);
        }

        // 2. Shared party pack.
        IndexPackItems(state.Inventory, -1, index);

        // 3. Area objects and actor containers (stored in ObjectStates under "actor:<area>@<id>") across all areas.
        foreach ((string key, WorldObjectState objState) in state.Features.ObjectStates)
        {
            if (objState.Removed)
            {
                continue;
            }

            if (key.StartsWith("actor:", StringComparison.Ordinal))
            {
                if (objState.Contents is not null && TrySplitObjectKey(key[6..], out string actorAreaId, out string actorId))
                {
                    for (int idx = 0; idx < objState.Contents.Count; idx++)
                    {
                        int capturedIdx = idx;
                        IndexItemCopyTree(objState.Contents[idx], path => EntityPlace.ActorItem(actorAreaId, actorId, capturedIdx, path), index);
                    }
                }

                continue;
            }

            if (!TrySplitObjectKey(key, out string areaId, out string objId))
            {
                continue;
            }

            index.Update(EntityPlace.AreaObject(areaId, objId), objState.ActiveConditions);
            if (objState.Contents is not null)
            {
                for (int idx = 0; idx < objState.Contents.Count; idx++)
                {
                    int capturedIdx = idx;
                    IndexItemCopyTree(objState.Contents[idx], path => EntityPlace.ObjectItem(areaId, objId, capturedIdx, path), index);
                }
            }
        }

        // 4. Floor items across all areas.
        Dictionary<(string AreaId, int X, int Y), int> floorCounters = [];
        foreach (FloorItem stack in state.Features.FloorItems)
        {
            (string, int, int) cellKey = (stack.Area.QualifiedId, stack.X, stack.Y);
            int idx = floorCounters.GetValueOrDefault(cellKey);
            floorCounters[cellKey] = idx + 1;
            IndexItemCopyTree(stack.Copy, path => EntityPlace.FloorItem(stack.Area.QualifiedId, stack.X, stack.Y, idx, path), index);
        }

        // 5. Sparse tile conditions across all areas.
        foreach ((string key, ConditionSet conds) in state.Features.TileConditions)
        {
            if (TrySplitTileKey(key, out string areaId, out int x, out int y))
            {
                index.Update(EntityPlace.Tile(areaId, x, y), conds);
            }
        }

        // 6. Sparse area actor conditions across all areas.
        foreach ((string key, ConditionSet conds) in state.Features.ActorConditions)
        {
            if (TrySplitObjectKey(key, out string areaId, out string actorId))
            {
                index.Update(EntityPlace.AreaActor(areaId, actorId), conds);
            }
        }

        // 7. Town vault items (including nested containers).
        if (state.Domains.Find(VaultDomain.Section) is VaultState vault)
        {
            IReadOnlyList<ItemCopy?> vaultCells = vault.Stored.CopyCells;
            for (int cell = 0; cell < vaultCells.Count; cell++)
            {
                if (vaultCells[cell] is ItemCopy copy)
                {
                    int capturedCell = cell;
                    IndexItemCopyTree(copy, path => EntityPlace.VaultItem(capturedCell, path), index);
                }
            }
        }

        index.MarkBuilt();
    }

    /// <summary>Ensures any <c>area.objects[].conditions</c> authored on <paramref name="area"/> are applied once on area init.</summary>
    public static void InitializeAreaConditions(CampaignRunner runner, Definition area, ConditionClockIndex index)
    {
        if (!area.Json.TryGetProperty("objects", out JsonElement objects) || objects.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        long nowMs = CurrentGameMs(runner);
        foreach (JsonElement obj in objects.EnumerateArray())
        {
            if (!obj.TryGetProperty("conditions", out JsonElement condsEl) || condsEl.ValueKind != JsonValueKind.Array || condsEl.GetArrayLength() == 0)
            {
                continue;
            }

            string objId = obj.GetProperty("id").GetString()!;
            string key = ObjectKey(area.QualifiedId, objId);
            if (runner.State.Features.ObjectStates.ContainsKey(key))
            {
                continue;
            }

            EntityPlace place = EntityPlace.AreaObject(area.QualifiedId, objId);
            List<PlayFact> ignored = [];
            foreach (JsonElement cEl in condsEl.EnumerateArray())
            {
                if (cEl.ValueKind == JsonValueKind.String
                    && runner.Rules.Find(DefinitionTypes.Condition, cEl.GetString()!, out _, area.Module) is Definition cond)
                {
                    ApplyCondition(runner, place, cond, nowMs, null, null, index, ignored, "initial");
                }
            }
        }
    }

    /// <summary>Applies <paramref name="condition"/> to <paramref name="place"/>, enforcing exclusive slots, default clock durations, periodic emit scheduling, condition-owned lighting, and index updates.</summary>
    public static bool ApplyCondition(
        CampaignRunner runner,
        EntityPlace place,
        Definition condition,
        long nowMs,
        long? explicitDurationMs,
        IReadOnlyDictionary<string, decimal>? values,
        ConditionClockIndex index,
        List<PlayFact> facts,
        string reason = "applied")
    {
        ResolvedEntity? holder = Resolve(runner, place);
        if (holder is null)
        {
            return false;
        }

        long? durMs = explicitDurationMs ?? SystemicDefinitions.DefaultDurationMsOf(condition, values);
        ConditionExpiry expiry = durMs is long d && d >= 0
            ? ConditionExpiry.GameMs(checked(nowMs + d))
            : ConditionExpiry.Permanent;

        long? intervalMs = SystemicDefinitions.EmitIntervalMsOf(condition);
        long? nextEmit = intervalMs is long iv && iv > 0 && SystemicDefinitions.EmitsOf(condition).Count > 0
            ? checked(nowMs + iv)
            : null;

        List<ActiveCondition> evicted = holder.Conditions.Apply(
            condition,
            expiry,
            values,
            nextEmit,
            replaceValues: values is not null,
            replaceExpiry: true);
        holder.CommitConditions?.Invoke(holder.Conditions);
        index.Update(place, holder.Conditions);

        if (evicted.Count > 0)
        {
            foreach (ActiveCondition old in evicted)
            {
                facts.Add(new ConditionTransitionFact(place.Key, holder.Name, old.Condition.QualifiedId, condition.QualifiedId, null, reason));
            }
        }
        else
        {
            facts.Add(new ConditionTransitionFact(place.Key, holder.Name, null, condition.QualifiedId, null, reason));
        }

        return true;
    }

    /// <summary>Removes <paramref name="condition"/> from <paramref name="place"/> and updates lighting and the due-time index.</summary>
    public static bool RemoveCondition(
        CampaignRunner runner,
        EntityPlace place,
        Definition condition,
        ConditionClockIndex index,
        List<PlayFact> facts,
        string reason = "removed")
    {
        ResolvedEntity? holder = Resolve(runner, place);
        if (holder is null || !holder.Conditions.Remove(condition))
        {
            return false;
        }

        holder.CommitConditions?.Invoke(holder.Conditions);
        index.Update(place, holder.Conditions);
        facts.Add(new ConditionTransitionFact(place.Key, holder.Name, condition.QualifiedId, null, null, reason));
        return true;
    }

    /// <summary>
    /// Unified 4-phase stimulus delivery (no in-action cascades):
    /// (1) Non-flooring <see cref="Evaluator.AdjustStimulus"/> over holder + materials + active conditions;
    /// (2) Active condition <c>ends</c> transitions (highest <c>at_least</c> met wins);
    /// (3) Bound <c>material</c> <c>catches</c> threshold bands &amp; <c>accumulate</c> (highest <c>at_least</c> met wins);
    /// (4) Creature track damage when the stimulus declares <c>default_track</c>.
    /// </summary>
    public static decimal DeliverStimulus(
        CampaignRunner runner,
        Definition stimulus,
        decimal rawAmount,
        EntityPlace targetPlace,
        EntityPlace? sourcePlace,
        long nowMs,
        DiceRoller dice,
        ConditionClockIndex index,
        List<PlayFact> facts,
        bool applyCreatureTrackDamage = true)
    {
        ResolvedEntity? holder = Resolve(runner, targetPlace);
        if (holder is null || rawAmount <= 0m)
        {
            return 0m;
        }

        // Capture recipient's area & spatial pose BEFORE delivery effects (e.g. fatal party defeat & respawn).
        string? capturedAreaId = holder.AreaId;
        double? capturedPosX = holder.WorldX ?? holder.X;
        double? capturedPosY = holder.WorldY ?? holder.Y;
        double? capturedPosZ = holder.WorldZ ?? (capturedPosX is not null && capturedPosY is not null ? 0.0 : null);
        if (holder.Place.Kind is EntityPlaceKind.PartyMember or EntityPlaceKind.WornItem or EntityPlaceKind.PackItem
            && ContinuousWorldDomain.IsActive(runner.State)
            && ContinuousWorldDomain.Find(runner.State.Domains) is ContinuousPoseState prePose)
        {
            capturedPosX = prePose.X;
            capturedPosY = prePose.Y;
            capturedPosZ = prePose.Z;
        }

        RuleSet rules = runner.Rules;
        List<Definition> materials = BoundMaterialsOf(rules, holder.Tags);

        // Phase 1: Non-flooring effective stimulus magnitude through existing damage_type modifiers.
        List<Definition> modifierSources = [];
        if (holder.Creature is Creature creature)
        {
            modifierSources.AddRange(creature.ModifierSources());
        }
        else
        {
            foreach (ActiveCondition active in holder.Conditions.Entries)
            {
                modifierSources.Add(active.Condition);
            }
        }

        modifierSources.AddRange(materials);
        Evaluator evaluator = new(rules, dice);
        decimal effective = evaluator.AdjustStimulus(
            stimulus.Id,
            rawAmount,
            modifierSources,
            holder.Creature,
            null,
            src => holder.Conditions.TryGetValues(src, out IReadOnlyDictionary<string, decimal> vals) ? vals : null);

        facts.Add(new StimulusDeliveredFact(stimulus.QualifiedId, rawAmount, effective, targetPlace.Key, holder.Name, sourcePlace?.Key));
        if (effective <= 0m)
        {
            return 0m;
        }

        // Phase 2: Consult active conditions' `ends` transitions (highest met at_least per active condition).
        HashSet<string> slotsTransitioned = new(StringComparer.Ordinal);
        bool transformed = false;
        foreach (ActiveCondition active in holder.Conditions.Entries.ToList())
        {
            ConditionEndSpec? bestEnd = SelectBestEnd(rules, active.Condition, stimulus, effective);
            if (bestEnd is null)
            {
                continue;
            }

            string? slot = active.Slot;
            if (slot is not null)
            {
                slotsTransitioned.Add(slot);
            }

            holder.Conditions.Remove(active.Condition);
            if (bestEnd.Text is not null)
            {
                facts.Add(new TextFact(bestEnd.Text));
            }

            if (bestEnd.TransformTo is string trId && holder.TransformInto?.Invoke(trId) == true)
            {
                transformed = true;
                index.Remove(targetPlace);
                facts.Add(new ConditionTransitionFact(targetPlace.Key, holder.Name, active.Condition.QualifiedId, null, trId, $"stimulus:{stimulus.Id}"));
                break;
            }

            if (bestEnd.BecomesRef is string becomesRef
                && rules.Find(DefinitionTypes.Condition, becomesRef, out _, active.Condition.Module) is Definition replacement)
            {
                long? durMs = SystemicDefinitions.DefaultDurationMsOf(replacement);
                ConditionExpiry exp = durMs is long d ? ConditionExpiry.GameMs(checked(nowMs + d)) : ConditionExpiry.Permanent;
                long? iv = SystemicDefinitions.EmitIntervalMsOf(replacement);
                long? nextEmit = iv is long ivMs && ivMs > 0 && SystemicDefinitions.EmitsOf(replacement).Count > 0 ? checked(nowMs + ivMs) : null;
                holder.Conditions.Apply(replacement, exp, null, nextEmit, replaceExpiry: true);
                facts.Add(new ConditionTransitionFact(targetPlace.Key, holder.Name, active.Condition.QualifiedId, replacement.QualifiedId, null, $"stimulus:{stimulus.Id}"));
            }
            else
            {
                facts.Add(new ConditionTransitionFact(targetPlace.Key, holder.Name, active.Condition.QualifiedId, null, null, $"stimulus:{stimulus.Id}"));
            }

            holder.CommitConditions?.Invoke(holder.Conditions);
            index.Update(targetPlace, holder.Conditions);
        }

        // Phase 3: Consult bound materials' `catches` threshold bands (highest met at_least wins).
        if (!transformed && materials.Count > 0)
        {
            List<(Definition Material, MaterialCatchSpec Catch)> matchedCatches = SelectBestMaterialCatches(runner, materials, stimulus, effective);
            foreach ((Definition mat, MaterialCatchSpec caught) in matchedCatches)
            {
                if (caught.AccumulateConditionRef is string accRef
                    && rules.Find(DefinitionTypes.Condition, accRef, out _, mat.Module) is Definition accCond)
                {
                    string? accSlot = ActiveCondition.ConditionSlotOf(accCond);
                    if (accSlot is not null && slotsTransitioned.Contains(accSlot))
                    {
                        continue;
                    }

                    ActiveCondition? existingInSlot = accSlot is not null ? holder.Conditions.FindInSlot(accSlot) : null;
                    if (existingInSlot is not null && existingInSlot.Condition != accCond)
                    {
                        continue;
                    }

                    ActiveCondition? entry = holder.Conditions.Find(accCond);
                    decimal currentVal = entry is not null && entry.Values.TryGetValue(caught.AccumulateValueKey, out decimal cur) ? cur : 0m;
                    decimal delta = caught.AccumulateBy ?? effective;
                    decimal nextVal = currentVal + delta;
                    decimal targetThreshold = caught.AccumulateAt ?? 1m;

                    if (nextVal >= targetThreshold)
                    {
                        holder.Conditions.Remove(accCond);
                        if (caught.Text is not null)
                        {
                            facts.Add(new TextFact(caught.Text));
                        }

                        if (caught.TransformTo is string trId && holder.TransformInto?.Invoke(trId) == true)
                        {
                            transformed = true;
                            index.Remove(targetPlace);
                            facts.Add(new ConditionTransitionFact(targetPlace.Key, holder.Name, accCond.QualifiedId, null, trId, $"accumulate:{stimulus.Id}", nextVal, targetThreshold));
                            break;
                        }

                        if (caught.AccumulateBecomesRef is string finRef
                            && rules.Find(DefinitionTypes.Condition, finRef, out _, mat.Module) is Definition finCond)
                        {
                            long? durMs = caught.DurationMs ?? SystemicDefinitions.DefaultDurationMsOf(finCond, caught.Values);
                            ConditionExpiry exp = durMs is long d ? ConditionExpiry.GameMs(checked(nowMs + d)) : ConditionExpiry.Permanent;
                            long? iv = SystemicDefinitions.EmitIntervalMsOf(finCond);
                            long? nextEmit = iv is long ivMs && ivMs > 0 && SystemicDefinitions.EmitsOf(finCond).Count > 0 ? checked(nowMs + ivMs) : null;
                            holder.Conditions.Apply(finCond, exp, caught.Values, nextEmit, replaceExpiry: true);
                            facts.Add(new ConditionTransitionFact(targetPlace.Key, holder.Name, accCond.QualifiedId, finCond.QualifiedId, null, $"accumulate:{stimulus.Id}", nextVal, targetThreshold));
                        }
                        else
                        {
                            facts.Add(new ConditionTransitionFact(targetPlace.Key, holder.Name, accCond.QualifiedId, null, null, $"accumulate:{stimulus.Id}", nextVal, targetThreshold));
                        }
                    }
                    else
                    {
                        Dictionary<string, decimal> updatedVals = entry is not null
                            ? new Dictionary<string, decimal>(entry.Values, StringComparer.Ordinal)
                            : new Dictionary<string, decimal>(StringComparer.Ordinal);
                        updatedVals[caught.AccumulateValueKey] = nextVal;
                        holder.Conditions.Apply(accCond, entry?.Expiry, updatedVals, entry?.NextEmitGameMs);
                        facts.Add(new ConditionTransitionFact(targetPlace.Key, holder.Name, null, accCond.QualifiedId, null, $"accumulate:{stimulus.Id}", nextVal, targetThreshold));
                    }

                    holder.CommitConditions?.Invoke(holder.Conditions);
                    index.Update(targetPlace, holder.Conditions);
                }
                else if (caught.TransformTo is string immediateTrId)
                {
                    if (caught.Text is not null)
                    {
                        facts.Add(new TextFact(caught.Text));
                    }

                    if (holder.TransformInto?.Invoke(immediateTrId) == true)
                    {
                        transformed = true;
                        index.Remove(targetPlace);
                        facts.Add(new ConditionTransitionFact(targetPlace.Key, holder.Name, null, null, immediateTrId, $"material:{mat.Id}"));
                        break;
                    }
                }
                else if (caught.BecomesRef is string becomesRef
                    && rules.Find(DefinitionTypes.Condition, becomesRef, out _, mat.Module) is Definition targetCond)
                {
                    string? slot = ActiveCondition.ConditionSlotOf(targetCond);
                    if (slot is not null && (slotsTransitioned.Contains(slot) || holder.Conditions.FindInSlot(slot) is not null))
                    {
                        // Material catches only apply when the exclusive slot is empty (and wasn't just emptied in this same delivery).
                        continue;
                    }

                    if (caught.Text is not null)
                    {
                        facts.Add(new TextFact(caught.Text));
                    }

                    ApplyCondition(runner, targetPlace, targetCond, nowMs, caught.DurationMs, caught.Values, index, facts, $"material:{mat.Id}");
                    if (slot is not null)
                    {
                        slotsTransitioned.Add(slot);
                    }
                }
            }
        }

        // Phase 4: Creature track damage if stimulus declares default_track (floored to whole HP as in AdjustDamage).
        if (applyCreatureTrackDamage
            && holder.Creature is Creature targetCreature
            && stimulus.Json.TryGetProperty("default_track", out JsonElement trackEl)
            && trackEl.ValueKind == JsonValueKind.String
            && rules.Find(DefinitionTypes.Track, trackEl.GetString()!, out _, stimulus.Module) is Definition track)
        {
            decimal floored = decimal.Floor(effective);
            if (floored > 0m)
            {
                TrackOperations.Damage(evaluator, targetCreature, track, floored);
                if (holder.Character is Character ch)
                {
                    SceneOperations.Sync(ch, targetCreature);
                    int memberNumber = runner.State.Party.IndexOf(ch) + 1;
                    facts.Add(new SceneDamageFact(memberNumber, ch.Name, track, floored, targetCreature.Track(track.Id).Current ?? 0m, stimulus.Id));
                    if (runner.State.PendingCombat is null
                        && Domains.Tactics.TacticsArea.Find(runner.Rules, runner.State.Area.QualifiedId) is null)
                    {
                        runner.PartyStatus.CheckNonCombatPartyDefeat(dice, facts);
                    }
                }
            }
        }

        if (runner.Rules.Domains.EventPoints.Contains(SystemicHooks.StimulusDelivered))
        {
            string targetToken = holder.Place.Kind == EntityPlaceKind.Tile
                ? $"tile:{holder.Place.X},{holder.Place.Y}"
                : holder.Place.TargetId ?? holder.Name;

            new CampaignContext(runner, dice, facts).Raise(
                SystemicHooks.StimulusDelivered,
                new StimulusDeliveredRaised(
                    stimulus.QualifiedId,
                    rawAmount,
                    effective,
                    targetToken,
                    holder.Kind,
                    nowMs,
                    capturedAreaId,
                    holder.Place.Key,
                    sourcePlace?.Key,
                    capturedPosX,
                    capturedPosY,
                    capturedPosZ));
        }

        return effective;
    }

    /// <summary>Drains all cross-area expiries and periodic emissions due at or before <paramref name="nowMs"/> in strict <c>(DueGameMs, EntityPlace)</c> order.</summary>
    public static void AdvanceClock(CampaignRunner runner, long nowMs, DiceRoller dice, ConditionClockIndex index, List<PlayFact> facts)
    {
        RuleSet rules = runner.Rules;
        while (true)
        {
            if (!index.IsBuilt)
            {
                RebuildIndex(runner, index);
            }

            if (!index.TryPopDue(nowMs, out long dueMs, out EntityPlace? place))
            {
                break;
            }
            ResolvedEntity? holder = Resolve(runner, place!);
            if (holder is null)
            {
                continue;
            }

            bool transformed = false;
            List<(Definition Condition, ConditionEmitSpec Spec)> pendingEmits = [];

            foreach (ActiveCondition entry in holder.Conditions.Entries.ToList())
            {
                bool expired = entry.Expiry.Kind == ConditionExpiryKind.GameMs && entry.Expiry.LongValue <= dueMs;
                bool emitDue = entry.NextEmitGameMs is long nextEmit && nextEmit <= dueMs;

                if (emitDue && (!expired || entry.NextEmitGameMs!.Value <= entry.Expiry.LongValue))
                {
                    foreach (ConditionEmitSpec spec in SystemicDefinitions.EmitsOf(entry.Condition))
                    {
                        pendingEmits.Add((entry.Condition, spec));
                    }

                    long? interval = SystemicDefinitions.EmitIntervalMsOf(entry.Condition);
                    entry.NextEmitGameMs = interval is long iv && iv > 0 && !expired
                        ? checked(entry.NextEmitGameMs!.Value + iv)
                        : null;
                }

                if (expired)
                {
                    holder.Conditions.Remove(entry.Condition);
                    ConditionExpireSpec? onExpire = SystemicDefinitions.OnExpireOf(entry.Condition);
                    if (onExpire?.Text is not null)
                    {
                        facts.Add(new TextFact(onExpire.Text));
                    }

                    if (onExpire?.TransformTo is string trId && holder.TransformInto?.Invoke(trId) == true)
                    {
                        transformed = true;
                        facts.Add(new ConditionTransitionFact(place!.Key, holder.Name, entry.Condition.QualifiedId, null, trId, "expired"));
                        break;
                    }

                    if (onExpire?.BecomesRef is string becomesRef
                        && rules.Find(DefinitionTypes.Condition, becomesRef, out _, entry.Condition.Module) is Definition nextCond)
                    {
                        long? durMs = SystemicDefinitions.DefaultDurationMsOf(nextCond);
                        ConditionExpiry nextExp = durMs is long d ? ConditionExpiry.GameMs(checked(dueMs + d)) : ConditionExpiry.Permanent;
                        long? nextIv = SystemicDefinitions.EmitIntervalMsOf(nextCond);
                        long? nextEm = nextIv is long ivMs && ivMs > 0 && SystemicDefinitions.EmitsOf(nextCond).Count > 0 ? checked(dueMs + ivMs) : null;
                        holder.Conditions.Apply(nextCond, nextExp, null, nextEm, replaceExpiry: true);
                        facts.Add(new ConditionTransitionFact(place!.Key, holder.Name, entry.Condition.QualifiedId, nextCond.QualifiedId, null, "expired"));
                    }
                    else
                    {
                        facts.Add(new ConditionTransitionFact(place!.Key, holder.Name, entry.Condition.QualifiedId, null, null, "expired"));
                    }
                }
            }

            if (!transformed)
            {
                holder.CommitConditions?.Invoke(holder.Conditions);
                index.Update(place!, holder.Conditions);
            }

            // Deliver due emissions to resolved scopes (self-excluded & deduplicated).
            foreach ((Definition emitCond, ConditionEmitSpec emit) in pendingEmits)
            {
                if (emit.WhenPath is string whenPath && !runner.IsTrue(emitCond, whenPath))
                {
                    continue;
                }

                if (rules.Find(SystemicDefinitions.Stimulus, emit.StimulusRef, out _, emitCond.Module) is not Definition stim)
                {
                    continue;
                }

                List<EntityPlace> targets = ResolveEmissionTargets(runner, holder, emit.Scope, emit.Respect);
                foreach (EntityPlace target in targets)
                {
                    DeliverStimulus(runner, stim, emit.Amount, target, place, dueMs, dice, index, facts);
                }
            }
        }
    }

    /// <summary>Resolves all target places in <paramref name="scope"/> relative to <paramref name="source"/>, excluding self and deduplicating by key.</summary>
    public static List<EntityPlace> ResolveEmissionTargets(CampaignRunner runner, ResolvedEntity source, string scope, string? respect = null)
    {
        HashSet<string> seen = new(StringComparer.Ordinal) { source.Place.Key };
        List<EntityPlace> targets = [];

        void Add(EntityPlace p)
        {
            if (seen.Add(p.Key))
            {
                targets.Add(p);
            }
        }

        string[] scopes = scope == "touching"
            ? ["contents", "container", "holder", "cell"]
            : [scope];

        CampaignState state = runner.State;
        foreach (string s in scopes)
        {
            switch (s)
            {
                case "contents":
                    if (source.Place.Kind == EntityPlaceKind.AreaObject
                        && source.ObjectState?.Contents is List<ItemCopy> objItems)
                    {
                        for (int i = 0; i < objItems.Count; i++)
                        {
                            Add(EntityPlace.ObjectItem(source.Place.AreaId!, source.Place.TargetId!, i));
                        }
                    }
                    else if (source.ItemCopy is ItemCopy containerItem && containerItem.Contents.Count > 0)
                    {
                        for (int i = 0; i < containerItem.Contents.Count; i++)
                        {
                            if (containerItem.Contents[i] is not null)
                            {
                                Add(ChildItemPlace(source.Place, i));
                            }
                        }
                    }

                    break;

                case "container":
                    if (ParentContainerPlace(source.Place) is EntityPlace parent)
                    {
                        Add(parent);
                    }

                    break;

                case "holder":
                    if (source.Place.Kind is EntityPlaceKind.WornItem or EntityPlaceKind.PackItem && source.Place.MemberIndex >= 0)
                    {
                        Add(EntityPlace.PartyMember(source.Place.MemberIndex));
                    }
                    else if (source.Place.Kind == EntityPlaceKind.ObjectItem)
                    {
                        Add(EntityPlace.AreaObject(source.Place.AreaId!, source.Place.TargetId!));
                    }

                    break;

                case "cell":
                    if (source.AreaId is string cArea && source.X is int cx && source.Y is int cy)
                    {
                        CollectCellEntities(runner, cArea, cx, cy, Add);
                    }

                    break;

                case "adjacent":
                    if (source.AreaId is string aArea && source.X is int ax && source.Y is int ay)
                    {
                        Definition? areaDef = respect is not null
                            ? runner.Rules.Find(DefinitionTypes.Area, aArea, out _)
                            : null;
                        foreach ((int dx, int dy, Facing dir) in new[] { (0, -1, Facing.North), (1, 0, Facing.East), (0, 1, Facing.South), (-1, 0, Facing.West) })
                        {
                            int nx = ax + dx;
                            int ny = ay + dy;
                            if (respect is not null && areaDef is not null && !CanTraverseAdjacent(runner, areaDef, ax, ay, dir, nx, ny, respect))
                            {
                                continue;
                            }

                            CollectCellEntities(runner, aArea, nx, ny, Add);
                        }
                    }

                    break;
            }
        }

        return targets;
    }

    /// <summary>Returns the current unified campaign time in whole milliseconds.</summary>
    public static long CurrentGameMs(CampaignRunner runner)
    {
        long timeMs = runner.State.Time.GameMs;
        return Math.Max(timeMs, runner.State.Clock.ElapsedMs);
    }

    /// <summary>Returns all <c>material</c> definitions matching <paramref name="tags"/>, with declared <c>overrides</c> suppressing overridden materials.</summary>
    public static List<Definition> BoundMaterialsOf(RuleSet rules, IReadOnlySet<string> tags)
    {
        if (tags.Count == 0)
        {
            return [];
        }

        List<Definition> matched = [];
        foreach (Definition mat in rules.OfType(SystemicDefinitions.Material))
        {
            string tag = mat.Json.GetProperty("tag").GetString()!;
            if (tags.Contains(tag))
            {
                matched.Add(mat);
            }
        }

        if (matched.Count <= 1)
        {
            return matched;
        }

        HashSet<string> overridden = new(StringComparer.Ordinal);
        foreach (Definition mat in matched)
        {
            foreach (string targetRef in SystemicDefinitions.OverridesOf(mat))
            {
                if (rules.Find(SystemicDefinitions.Material, targetRef, out _, mat.Module) is Definition target)
                {
                    overridden.Add(target.QualifiedId);
                }
            }
        }

        return matched.Where(m => !overridden.Contains(m.QualifiedId)).ToList();
    }

    /// <summary>Returns the highest condition-owned <c>light_radius</c> active on the party or current area objects, if any.</summary>
    public static int MaxConditionLightRadius(CampaignRunner runner)
    {
        int best = 0;
        foreach (Character member in runner.State.Party)
        {
            foreach (ActiveCondition ac in member.ActiveConditions.Entries)
            {
                if (SystemicDefinitions.LightRadiusOf(ac.Condition) is double r)
                {
                    best = Math.Max(best, (int)Math.Ceiling(r));
                }
            }

            foreach (ItemCopy worn in member.Equipment.Copies)
            {
                foreach (ActiveCondition ac in worn.Conditions)
                {
                    if (SystemicDefinitions.LightRadiusOf(ac.Condition) is double r)
                    {
                        best = Math.Max(best, (int)Math.Ceiling(r));
                    }
                }
            }
        }

        string areaPrefix = runner.State.Area.QualifiedId + "@";
        foreach ((string key, WorldObjectState objState) in runner.State.Features.ObjectStates)
        {
            if (objState.Removed || !key.StartsWith(areaPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (ActiveCondition ac in objState.ActiveConditions.Entries)
            {
                if (SystemicDefinitions.LightRadiusOf(ac.Condition) is double r)
                {
                    best = Math.Max(best, (int)Math.Ceiling(r));
                }
            }
        }

        return best;
    }

    public static string ObjectKey(string areaQualifiedId, string objectId) => $"{areaQualifiedId}@{objectId}";

    public static string TileKey(string areaQualifiedId, int x, int y) => $"{areaQualifiedId}@{x},{y}";

    internal static WorldObjectState GetOrCreateObjectState(CampaignState state, Definition area, string objectId, JsonElement objJson, RuleSet rules)
    {
        string key = ObjectKey(area.QualifiedId, objectId);
        if (!state.Features.ObjectStates.TryGetValue(key, out WorldObjectState? objState))
        {
            objState = new WorldObjectState();
            if (objJson.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                List<ItemCopy> initial = [];
                foreach (JsonElement el in itemsEl.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String
                        && rules.Find(DefinitionTypes.Item, el.GetString()!, out _, area.Module) is Definition itemDef)
                    {
                        initial.Add(ItemCopy.Default(itemDef));
                    }
                }

                objState.Contents = initial;
            }

            state.Features.ObjectStates[key] = objState;
        }
        else if (objState.Contents is null && objJson.TryGetProperty("items", out JsonElement itemsEl2) && itemsEl2.ValueKind == JsonValueKind.Array)
        {
            List<ItemCopy> initial = [];
            foreach (JsonElement el in itemsEl2.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String
                    && rules.Find(DefinitionTypes.Item, el.GetString()!, out _, area.Module) is Definition itemDef)
                {
                    initial.Add(ItemCopy.Default(itemDef));
                }
            }

            objState.Contents = initial;
        }

        return objState;
    }

    private static void SyncConditionLighting(WorldObjectState objState)
    {
        bool hasConditionLight = objState.ActiveConditions.Entries.Any(e => SystemicDefinitions.LightRadiusOf(e.Condition) is > 0);
        if (hasConditionLight)
        {
            objState.Lit = true;
        }
        else if (objState.Lit == true)
        {
            objState.Lit = false;
        }
    }

    private static ConditionEndSpec? SelectBestEnd(RuleSet rules, Definition condition, Definition stimulus, decimal effective)
    {
        ConditionEndSpec? best = null;
        foreach (ConditionEndSpec end in SystemicDefinitions.EndsOf(condition))
        {
            if (rules.Find(SystemicDefinitions.Stimulus, end.StimulusRef, out _, condition.Module) != stimulus)
            {
                continue;
            }

            if (effective < end.AtLeast)
            {
                continue;
            }

            if (best is null || end.AtLeast > best.AtLeast)
            {
                best = end;
            }
        }

        return best;
    }

    internal static bool CanTraverseAdjacent(CampaignRunner runner, Definition area, int ax, int ay, Facing dir, int nx, int ny, string respect)
    {
        AreaMap map = AutoTiler.MapOf(runner.Rules, area);
        if (!map.Contains(nx, ny))
        {
            return false;
        }

        Edge effective = AreaMap.EffectiveEdge(runner.Grid.EdgeFor(area, map, ax, ay, dir), dir);
        if (effective != Edge.Open)
        {
            return false;
        }

        runner.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        return respect switch
        {
            "open_edges" => true,
            "passability" => tilemap is null || runner.Grid.IsTilemapCellPassable(area, tilemap, nx, ny, out _),
            "line_of_sight" => !runner.Lighting.DoesCellBlockSight(area, tilemap, nx, ny),
            _ => true,
        };
    }

    private static List<(Definition Material, MaterialCatchSpec Catch)> SelectBestMaterialCatches(
        CampaignRunner runner,
        List<Definition> materials,
        Definition stimulus,
        decimal effective)
    {
        RuleSet rules = runner.Rules;
        // Group candidate catches by target slot bucket (or "__transform__" / "__unslotted__:<condId>")
        // and pick the highest met `at_least` threshold band in each bucket.
        Dictionary<string, (Definition Material, MaterialCatchSpec Catch)> bestByBucket = new(StringComparer.Ordinal);
        foreach (Definition mat in materials)
        {
            foreach (MaterialCatchSpec caught in SystemicDefinitions.CatchesOf(mat))
            {
                if (rules.Find(SystemicDefinitions.Stimulus, caught.StimulusRef, out _, mat.Module) != stimulus)
                {
                    continue;
                }

                if (effective < caught.AtLeast)
                {
                    continue;
                }

                if (caught.WhenPath is string whenPath && !runner.IsTrue(mat, whenPath))
                {
                    continue;
                }

                string bucket = CatchBucketKey(rules, mat, caught);
                if (!bestByBucket.TryGetValue(bucket, out (Definition Material, MaterialCatchSpec Catch) existing)
                    || caught.AtLeast > existing.Catch.AtLeast)
                {
                    bestByBucket[bucket] = (mat, caught);
                }
            }
        }

        return bestByBucket.Values.ToList();
    }

    internal static string CatchBucketKey(RuleSet rules, Definition mat, MaterialCatchSpec caught)
    {
        if (caught.BecomesRef is string bRef
            && rules.Find(DefinitionTypes.Condition, bRef, out _, mat.Module) is Definition bCond)
        {
            return ActiveCondition.ConditionSlotOf(bCond) is string slot ? $"slot:{slot}" : $"cond:{bCond.QualifiedId}";
        }

        if (caught.AccumulateConditionRef is string aRef
            && rules.Find(DefinitionTypes.Condition, aRef, out _, mat.Module) is Definition aCond)
        {
            return ActiveCondition.ConditionSlotOf(aCond) is string slot ? $"slot:{slot}" : $"cond:{aCond.QualifiedId}";
        }

        return "__transform__";
    }

    private static void CollectCellEntities(CampaignRunner runner, string areaId, int x, int y, Action<EntityPlace> add)
    {
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;
        if (rules.Find(DefinitionTypes.Area, areaId, out _) is not Definition area)
        {
            return;
        }

        // Tile itself.
        (_, _, bool inBounds) = ReadTileInfo(rules, area, x, y);
        if (!inBounds)
        {
            return;
        }

        add(EntityPlace.Tile(areaId, x, y));

        // Party members standing on this cell.
        if (state.Area.QualifiedId == areaId && state.X == x && state.Y == y)
        {
            for (int i = 0; i < state.Party.Count; i++)
            {
                add(EntityPlace.PartyMember(i));
            }
        }

        // Area objects sitting on this cell.
        if (area.Json.TryGetProperty("objects", out JsonElement objects) && objects.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement obj in objects.EnumerateArray())
            {
                string objId = obj.GetProperty("id").GetString()!;
                string key = ObjectKey(areaId, objId);
                state.Features.ObjectStates.TryGetValue(key, out WorldObjectState? objState);
                if (objState?.Removed == true)
                {
                    continue;
                }

                int ox = objState?.X ?? obj.GetProperty("at")[0].GetInt32();
                int oy = objState?.Y ?? obj.GetProperty("at")[1].GetInt32();
                if (ox == x && oy == y)
                {
                    add(EntityPlace.AreaObject(areaId, objId));
                }
            }
        }

        // Floor items on this cell.
        int floorIdx = 0;
        foreach (FloorItem stack in state.Features.FloorItems)
        {
            if (stack.Area.QualifiedId == areaId && stack.X == x && stack.Y == y)
            {
                add(EntityPlace.FloorItem(areaId, x, y, floorIdx));
                floorIdx++;
            }
        }

        // Area actors on this cell.
        if (area.Json.TryGetProperty("actors", out JsonElement actors) && actors.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement actor in actors.EnumerateArray())
            {
                if (actor.TryGetProperty("at", out JsonElement atEl) && atEl.GetArrayLength() >= 2
                    && atEl[0].GetInt32() == x && atEl[1].GetInt32() == y
                    && actor.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
                {
                    add(EntityPlace.AreaActor(areaId, idEl.GetString()!));
                }
            }
        }
    }

    private static (string Name, HashSet<string> Tags, bool InBounds) ReadTileInfo(RuleSet rules, Definition area, int x, int y)
    {
        if (rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? resolved))
        {
            if (x < 0 || x >= resolved.Width || y < 0 || y >= resolved.Height)
            {
                return ("Tile", [], false);
            }

            HashSet<string> tags = new(StringComparer.OrdinalIgnoreCase);
            string name = "Tile";
            if (resolved.Tileset.Definition.Json.TryGetProperty("tiles", out JsonElement resolvedTilesMap)
                && resolvedTilesMap.ValueKind == JsonValueKind.Object)
            {
                for (int l = 0; l < resolved.Layers.Count; l++)
                {
                    IReadOnlyList<string> rows = resolved.Layers[l].RawRows;
                    if (y >= rows.Count || x >= rows[y].Length)
                    {
                        continue;
                    }

                    string glyph = rows[y][x].ToString();
                    if (glyph == " " && l > 0)
                    {
                        continue;
                    }

                    if (resolvedTilesMap.TryGetProperty(glyph, out JsonElement tileDef) && tileDef.ValueKind == JsonValueKind.Object)
                    {
                        if (l == 0 && tileDef.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String)
                        {
                            name = nEl.GetString()!;
                        }

                        foreach (string tag in SystemicDefinitions.ReadTags(tileDef))
                        {
                            tags.Add(tag);
                        }
                    }
                }
            }

            return (name, tags, true);
        }

        if (area.Json.TryGetProperty("tilemap", out JsonElement tm) && tm.ValueKind == JsonValueKind.Object && tm.TryGetProperty("layers", out JsonElement layers))
        {
            if (layers.GetArrayLength() == 0)
            {
                return ("Tile", [], false);
            }

            JsonElement ground = layers[0];
            int height = ground.GetArrayLength();
            if (y < 0 || y >= height)
            {
                return ("Tile", [], false);
            }

            string row = ground[y].GetString()!;
            if (x < 0 || x >= row.Length)
            {
                return ("Tile", [], false);
            }

            HashSet<string> tags = new(StringComparer.OrdinalIgnoreCase);
            string name = "Tile";
            if (tm.TryGetProperty("tileset", out JsonElement tsEl) && tsEl.ValueKind == JsonValueKind.String
                && rules.Find(DefinitionTypes.Tileset, tsEl.GetString()!, out _, area.Module) is Definition tileset
                && tileset.Json.TryGetProperty("tiles", out JsonElement tilesMap) && tilesMap.ValueKind == JsonValueKind.Object)
            {
                // Collect tags from ground and any overlay layers at [x, y].
                for (int l = 0; l < layers.GetArrayLength(); l++)
                {
                    JsonElement layer = layers[l];
                    if (y >= layer.GetArrayLength())
                    {
                        continue;
                    }

                    string lRow = layer[y].GetString()!;
                    if (x >= lRow.Length)
                    {
                        continue;
                    }

                    string glyph = lRow[x].ToString();
                    if (glyph == " " && l > 0)
                    {
                        continue;
                    }

                    if (tilesMap.TryGetProperty(glyph, out JsonElement tileDef) && tileDef.ValueKind == JsonValueKind.Object)
                    {
                        if (l == 0 && tileDef.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String)
                        {
                            name = nEl.GetString()!;
                        }

                        foreach (string tag in SystemicDefinitions.ReadTags(tileDef))
                        {
                            tags.Add(tag);
                        }
                    }
                }
            }

            return (name, tags, true);
        }

        if (area.Json.TryGetProperty("map", out JsonElement mapEl))
        {
            List<string> rows = [.. mapEl.EnumerateArray().Select(r => r.GetString()!)];
            AreaMap? map = AreaMap.Parse(rows, []);
            return map is not null && map.Contains(x, y) ? ("Floor", [], true) : ("Tile", [], false);
        }

        return ("Tile", [], x >= 0 && y >= 0);
    }

    private static bool TryFindAreaObject(Definition area, string objectId, out JsonElement objJson)
    {
        objJson = default;
        if (!area.Json.TryGetProperty("objects", out JsonElement objects) || objects.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement obj in objects.EnumerateArray())
        {
            if (obj.TryGetProperty("id", out JsonElement idEl) && string.Equals(idEl.GetString(), objectId, StringComparison.Ordinal))
            {
                objJson = obj;
                return true;
            }
        }

        return false;
    }

    private static bool TryFindAreaActor(Definition area, string actorId, out JsonElement actorJson)
    {
        actorJson = default;
        if (!area.Json.TryGetProperty("actors", out JsonElement actors) || actors.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement actor in actors.EnumerateArray())
        {
            if (actor.TryGetProperty("id", out JsonElement idEl) && string.Equals(idEl.GetString(), actorId, StringComparison.Ordinal))
            {
                actorJson = actor;
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> CollectCreatureTags(Creature creature)
    {
        HashSet<string> tags = new(creature.Tags, StringComparer.OrdinalIgnoreCase);
        foreach (Definition source in creature.ModifierSources())
        {
            foreach (string tag in SystemicDefinitions.ReadTags(source.Json))
            {
                tags.Add(tag);
            }
        }

        return tags;
    }

    private static int FindWornEquipIndex(RuleSet rules, Character member, string slotId, int slotPosition)
    {
        int seen = 0;
        for (int i = 0; i < member.Equipment.Count; i++)
        {
            ItemCopy copy = member.Equipment.CopyAt(i);
            string? slot = SlotOfItem(rules, copy.Item);
            if (string.Equals(slot, slotId, StringComparison.Ordinal))
            {
                if (seen == slotPosition)
                {
                    return i;
                }

                seen++;
            }
        }

        return -1;
    }

    internal static string SlotOfItem(RuleSet rules, Definition item)
    {
        if (item.Json.TryGetProperty("slot", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String)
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

    private static void IndexWornItems(RuleSet rules, Character member, int memberIndex, ConditionClockIndex index)
    {
        Dictionary<string, int> slotCounts = new(StringComparer.Ordinal);
        for (int i = 0; i < member.Equipment.Count; i++)
        {
            ItemCopy copy = member.Equipment.CopyAt(i);
            string slot = SlotOfItem(rules, copy.Item);
            int pos = slotCounts.GetValueOrDefault(slot);
            slotCounts[slot] = pos + 1;
            IndexItemCopyTree(copy, path => EntityPlace.WornItem(memberIndex, slot, pos, path), index);
        }
    }

    private static void IndexPackItems(Pack pack, int memberIndex, ConditionClockIndex index)
    {
        IReadOnlyList<ItemCopy?> cells = pack.CopyCells;
        for (int cell = 0; cell < cells.Count; cell++)
        {
            if (cells[cell] is ItemCopy copy)
            {
                IndexItemCopyTree(copy, path => EntityPlace.PackItem(memberIndex, cell, path), index);
            }
        }
    }

    private static void IndexItemCopyTree(ItemCopy copy, Func<IReadOnlyList<int>?, EntityPlace> makePlace, ConditionClockIndex index, List<int>? path = null)
    {
        if (copy.Conditions.Count > 0)
        {
            index.Update(makePlace(path), copy.CopyConditionSet());
        }

        if (copy.Contents.Count == 0)
        {
            return;
        }

        List<int> childPath = path is null ? [] : [.. path];
        for (int i = 0; i < copy.Contents.Count; i++)
        {
            if (copy.Contents[i] is ItemCopy child)
            {
                childPath.Add(i);
                IndexItemCopyTree(child, makePlace, index, childPath);
                childPath.RemoveAt(childPath.Count - 1);
            }
        }
    }

    private static ItemCopy? FollowContainerPath(ItemCopy root, IReadOnlyList<int> path)
    {
        ItemCopy current = root;
        for (int i = 0; i < path.Count; i++)
        {
            int idx = path[i];
            if (idx < 0 || idx >= current.Contents.Count || current.Contents[idx] is not ItemCopy next)
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    private static ItemCopy ReplaceAtContainerPath(ItemCopy root, IReadOnlyList<int> path, Func<ItemCopy, ItemCopy> transform)
    {
        if (path.Count == 0)
        {
            return transform(root);
        }

        return ReplaceAtDepth(root, path, 0, transform);
    }

    private static ItemCopy ReplaceAtDepth(ItemCopy current, IReadOnlyList<int> path, int depth, Func<ItemCopy, ItemCopy> transform)
    {
        int idx = path[depth];
        ItemCopy child = current.Contents[idx]!;
        ItemCopy updatedChild = depth == path.Count - 1
            ? transform(child)
            : ReplaceAtDepth(child, path, depth + 1, transform);
        return current.PutInContainer(idx, updatedChild);
    }

    private static bool WriteFloorCopy(CampaignState state, EntityPlace place, Func<ItemCopy, ItemCopy> updateLeaf)
    {
        if (place.AreaId is null)
        {
            return false;
        }

        int seen = 0;
        int globalIndex = -1;
        for (int i = 0; i < state.Features.FloorItems.Count; i++)
        {
            FloorItem fi = state.Features.FloorItems[i];
            if (fi.Area.QualifiedId == place.AreaId && fi.X == place.X && fi.Y == place.Y)
            {
                if (seen == place.Index)
                {
                    globalIndex = i;
                    break;
                }

                seen++;
            }
        }

        if (globalIndex < 0)
        {
            return false;
        }

        FloorItem cur = state.Features.FloorItems[globalIndex];
        ItemCopy replaced = ReplaceAtContainerPath(cur.Copy, place.ContainerPath, updateLeaf);
        if (cur.Count > 1)
        {
            // Keep the addressed index in place for the mutated copy and append the untouched
            // remaining sibling so pre-existing cell indices on the same tile remain valid.
            state.Features.FloorItems[globalIndex] = new FloorItem
            {
                Area = cur.Area,
                X = cur.X,
                Y = cur.Y,
                WorldX = cur.WorldX,
                WorldY = cur.WorldY,
                WorldZ = cur.WorldZ,
                Copy = replaced,
                Count = 1,
            };
            state.Features.FloorItems.Add(new FloorItem
            {
                Area = cur.Area,
                X = cur.X,
                Y = cur.Y,
                WorldX = cur.WorldX,
                WorldY = cur.WorldY,
                WorldZ = cur.WorldZ,
                Copy = cur.Copy,
                Count = cur.Count - 1,
            });
            state.Domains.Find(SystemicDomain.Section)?.ClockIndex.MarkDirty();
        }
        else
        {
            state.Features.FloorItems[globalIndex] = new FloorItem
            {
                Area = cur.Area,
                X = cur.X,
                Y = cur.Y,
                WorldX = cur.WorldX,
                WorldY = cur.WorldY,
                WorldZ = cur.WorldZ,
                Copy = replaced,
                Count = 1,
            };
        }

        return true;
    }

    private static EntityPlace ChildItemPlace(EntityPlace parent, int childSlot)
    {
        int[] nextPath = [.. parent.ContainerPath, childSlot];
        return parent.Kind switch
        {
            EntityPlaceKind.WornItem => EntityPlace.WornItem(parent.MemberIndex, parent.Slot!, parent.SlotPosition, nextPath),
            EntityPlaceKind.PackItem => EntityPlace.PackItem(parent.MemberIndex, parent.Index, nextPath),
            EntityPlaceKind.VaultItem => EntityPlace.VaultItem(parent.Index, nextPath),
            EntityPlaceKind.ObjectItem => EntityPlace.ObjectItem(parent.AreaId!, parent.TargetId!, parent.Index, nextPath),
            EntityPlaceKind.ActorItem => EntityPlace.ActorItem(parent.AreaId!, parent.TargetId!, parent.Index, nextPath),
            EntityPlaceKind.FloorItem => EntityPlace.FloorItem(parent.AreaId!, parent.X, parent.Y, parent.Index, nextPath),
            _ => parent,
        };
    }

    private static EntityPlace? ParentContainerPlace(EntityPlace child)
    {
        if (child.ContainerPath.Count > 0)
        {
            int[] parentPath = child.ContainerPath.Take(child.ContainerPath.Count - 1).ToArray();
            return child.Kind switch
            {
                EntityPlaceKind.WornItem => EntityPlace.WornItem(child.MemberIndex, child.Slot!, child.SlotPosition, parentPath),
                EntityPlaceKind.PackItem => EntityPlace.PackItem(child.MemberIndex, child.Index, parentPath),
                EntityPlaceKind.VaultItem => EntityPlace.VaultItem(child.Index, parentPath),
                EntityPlaceKind.ObjectItem => EntityPlace.ObjectItem(child.AreaId!, child.TargetId!, child.Index, parentPath),
                EntityPlaceKind.ActorItem => EntityPlace.ActorItem(child.AreaId!, child.TargetId!, child.Index, parentPath),
                EntityPlaceKind.FloorItem => EntityPlace.FloorItem(child.AreaId!, child.X, child.Y, child.Index, parentPath),
                _ => null,
            };
        }

        return child.Kind switch
        {
            EntityPlaceKind.ObjectItem => EntityPlace.AreaObject(child.AreaId!, child.TargetId!),
            EntityPlaceKind.ActorItem => EntityPlace.AreaActor(child.AreaId!, child.TargetId!),
            EntityPlaceKind.WornItem or EntityPlaceKind.PackItem when child.MemberIndex >= 0 => EntityPlace.PartyMember(child.MemberIndex),
            _ => null,
        };
    }

    private static bool TrySplitObjectKey(string key, out string areaId, out string targetId)
    {
        int at = key.LastIndexOf('@');
        if (at <= 0 || at >= key.Length - 1)
        {
            areaId = "";
            targetId = "";
            return false;
        }

        areaId = key[..at];
        targetId = key[(at + 1)..];
        return true;
    }

    private static bool TrySplitTileKey(string key, out string areaId, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (!TrySplitObjectKey(key, out areaId, out string coords))
        {
            return false;
        }

        int comma = coords.IndexOf(',');
        if (comma <= 0 || comma >= coords.Length - 1)
        {
            return false;
        }

        return int.TryParse(coords[..comma], out x) && int.TryParse(coords[(comma + 1)..], out y);
    }
}
