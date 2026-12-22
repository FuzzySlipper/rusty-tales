using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Registered <see cref="IWorldTargetProvider"/> owned by <see cref="WorldInteractionDomain"/>.
/// Exposes continuous 3D interactables (<c>interactable:&lt;area&gt;@&lt;id&gt;</c>), unbound
/// continuous door surfaces (<c>door:&lt;area&gt;@&lt;id&gt;</c>), and dropped 3D pickups
/// (<c>pickup:&lt;area&gt;@&lt;id&gt;</c>) at their actual 3D poses and extents without defaulting
/// to the active area or inferring Z from the querying player.
/// </summary>
internal sealed class WorldInteractionTargetProvider : IWorldTargetProvider
{
    public string Id => "world_interaction.targets";

    public IReadOnlyList<string> Prefixes => ["interactable", "door", "pickup"];

    public static string InteractablePlace(string areaId, string id) => $"interactable:{areaId}@{id}";

    public static string DoorPlace(string areaId, string id) => $"door:{areaId}@{id}";

    public static string PickupPlace(string areaId, string id) => $"pickup:{areaId}@{id}";

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignRunner runner = campaign.Runner;
        WorldInteractionState state = WorldInteractionDomain.StateOf(campaign.State);

        if (place.StartsWith("interactable:", StringComparison.Ordinal))
        {
            if (!TrySplitAreaTarget(place["interactable:".Length..], out string areaId, out string id)
                || runner.Rules.Find(DefinitionTypes.Area, areaId, out _) is not Definition area)
            {
                return null;
            }

            return ResolveInteractable(runner, area, state, id);
        }

        if (place.StartsWith("door:", StringComparison.Ordinal))
        {
            if (!TrySplitAreaTarget(place["door:".Length..], out string areaId, out string doorKey)
                || runner.Rules.Find(DefinitionTypes.Area, areaId, out _) is not Definition area
                || !ContinuousAreaConfig.IsContinuous(area))
            {
                return null;
            }

            return ResolveDoor(runner, area, state, doorKey);
        }

        if (place.StartsWith("pickup:", StringComparison.Ordinal))
        {
            if (!EntityPlace.TryParse(place, out EntityPlace? parsed)
                || parsed?.Kind != EntityPlaceKind.DroppedPickup
                || parsed.AreaId is null
                || parsed.TargetId is null)
            {
                return null;
            }

            DroppedPickup? pickup = state.DroppedPickups.FirstOrDefault(p =>
                string.Equals(p.AreaId, parsed.AreaId, StringComparison.Ordinal)
                && string.Equals(p.Id, parsed.TargetId, StringComparison.Ordinal));
            return pickup is null ? null : BuildPickupTarget(runner, state, pickup, parsed);
        }

        return null;
    }

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignRunner runner = campaign.Runner;
        if (runner.Rules.Find(DefinitionTypes.Area, areaId, out _) is not Definition area
            || !ContinuousAreaConfig.IsContinuous(area))
        {
            yield break;
        }

        WorldInteractionState state = WorldInteractionDomain.StateOf(campaign.State);
        HashSet<string> boundDoors = new(StringComparer.OrdinalIgnoreCase);

        if (area.Json.TryGetProperty("interactables", out JsonElement listEl) && listEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement item in listEl.EnumerateArray())
            {
                string path = $"$.interactables[{idx}]";
                idx++;
                if (item.TryGetProperty("door", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dEl.GetString()))
                {
                    boundDoors.Add(dEl.GetString()!);
                }

                if (BuildInteractableTarget(runner, area, state, item, path) is WorldTarget target)
                {
                    yield return target;
                }
            }
        }

        if (PlaceMeshDomain.HasPlaceMesh(area))
        {
            CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
            PlaceMeshAreaState pmArea = PlaceMeshDomain.StateOf(runner.State.Domains).Area(area.QualifiedId);
            foreach (PlaceDoorDef door in mesh.Doors.Values)
            {
                if (boundDoors.Contains(door.Id))
                {
                    continue;
                }

                if (BuildPlaceMeshDoorTarget(area, state, mesh, door, pmArea) is WorldTarget doorTarget)
                {
                    yield return doorTarget;
                }
            }
        }

        if (area.Json.TryGetProperty("map", out _))
        {
            foreach (WorldTarget mapDoor in EnumerateClosedMapDoorTargets(runner, area, state, boundDoors))
            {
                yield return mapDoor;
            }
        }

        foreach (DroppedPickup pickup in state.DroppedPickups)
        {
            if (string.Equals(pickup.AreaId, area.QualifiedId, StringComparison.Ordinal)
                && BuildPickupTarget(runner, state, pickup, EntityPlace.DroppedPickup(pickup.AreaId, pickup.Id)) is WorldTarget pickupTarget)
            {
                yield return pickupTarget;
            }
        }
    }

    public IEnumerable<string> EnumerateChildren(DomainContext context, string place)
    {
        if (place.StartsWith("pickup:", StringComparison.Ordinal)
            && Resolve(context, place)?.OwnerPayload is ResolvedEntity { ItemCopy: ItemCopy copy, Place: EntityPlace ep }
            && copy.Contents.Count > 0)
        {
            return CoreTargetHelpers.EnumerateNestedItemPlaces(ep, copy);
        }

        return [];
    }

    public string? ParentOf(DomainContext context, string place) =>
        place.StartsWith("pickup:", StringComparison.Ordinal)
        && EntityPlace.TryParse(place, out EntityPlace? ep)
        && ep is not null
            ? StimulusEngine.ParentContainerPlace(ep)?.Key
            : null;

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        if (WorldInteractionDomain.Find(CampaignContext.Of(context).State) is not WorldInteractionState state)
        {
            yield break;
        }

        foreach ((string key, ConditionSet conds) in state.Conditions)
        {
            if (conds.Count == 0)
            {
                continue;
            }

            if (key.StartsWith("door:", StringComparison.Ordinal))
            {
                yield return key;
            }
            else
            {
                yield return $"interactable:{key}";
            }
        }

        foreach (DroppedPickup pickup in state.DroppedPickups)
        {
            string areaId = pickup.AreaId;
            string pickupId = pickup.Id;
            foreach (string key in CoreTargetHelpers.EnumerateItemTreeConditionPlaces(
                pickup.Copy,
                path => EntityPlace.DroppedPickup(areaId, pickupId, path)))
            {
                yield return key;
            }
        }
    }

    private static WorldTarget? ResolveInteractable(CampaignRunner runner, Definition area, WorldInteractionState state, string id)
    {
        if (!area.Json.TryGetProperty("interactables", out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        int idx = 0;
        foreach (JsonElement item in listEl.EnumerateArray())
        {
            string path = $"$.interactables[{idx}]";
            idx++;
            if (item.TryGetProperty("id", out JsonElement idEl)
                && string.Equals(idEl.GetString(), id, StringComparison.Ordinal))
            {
                return BuildInteractableTarget(runner, area, state, item, path);
            }
        }

        return null;
    }

    private static WorldTarget? BuildInteractableTarget(
        CampaignRunner runner,
        Definition area,
        WorldInteractionState state,
        JsonElement item,
        string path)
    {
        string id = item.GetProperty("id").GetString()!;
        string kind = item.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String
            ? kEl.GetString()!
            : "fixture";
        bool autoCollect = item.TryGetProperty("auto_collect", out JsonElement acEl) && acEl.ValueKind == JsonValueKind.True;
        bool once = item.TryGetProperty("once", out JsonElement onceEl) && onceEl.ValueKind == JsonValueKind.True;
        bool opened = state.IsOpened(area.QualifiedId, id);
        if (opened && (autoCollect || once || string.Equals(kind, "pickup", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (!autoCollect && item.TryGetProperty("when", out _) && !WorldInteraction.EvalInteractableWhen(runner, area, $"{path}.when"))
        {
            return null;
        }

        return InteractableTarget(runner, area, state, item, path);
    }

    /// <summary>An interactable as a target, whether or not it is spent or shown now.</summary>
    internal static WorldTarget InteractableTarget(
        CampaignRunner runner,
        Definition area,
        WorldInteractionState state,
        JsonElement item,
        string path)
    {
        string id = item.GetProperty("id").GetString()!;
        string kind = item.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String
            ? kEl.GetString()!
            : "fixture";
        bool isSecret = item.TryGetProperty("perception", out _);
        bool concealed = isSecret && !state.IsSecretDiscovered(area.QualifiedId, id);

        string name = item.GetProperty("name").GetString()!;
        JsonElement posEl = item.GetProperty("pos");
        double px = posEl[0].GetDouble();
        double py = posEl[1].GetDouble();
        double pz = posEl[2].GetDouble();
        double radius = item.TryGetProperty("radius", out JsonElement radEl) && radEl.ValueKind == JsonValueKind.Number
            ? radEl.GetDouble()
            : 0.5;

        double height = radius * 2.0;
        double aimZ = pz;
        if (item.TryGetProperty("sprite", out _) || item.TryGetProperty("height", out _))
        {
            double baseHeight = item.TryGetProperty("height", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.Number
                ? hEl.GetDouble()
                : item.TryGetProperty("sprite", out _)
                    && runner.Rules.TryReference(area, $"{path}.sprite") is Definition spriteAsset
                    && spriteAsset.Json.TryGetProperty("height", out JsonElement ahEl)
                    && ahEl.ValueKind == JsonValueKind.Number
                    ? ahEl.GetDouble()
                    : 0.75;
            double scale = item.TryGetProperty("scale", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.Number
                ? scEl.GetDouble()
                : 1.0;
            height = Math.Max(0.05, baseHeight * scale);
            aimZ = pz + (height * 0.5);
        }

        string? doorId = item.TryGetProperty("door", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null;
        string? switchId = item.TryGetProperty("switch", out JsonElement swEl) && swEl.ValueKind == JsonValueKind.String ? swEl.GetString() : null;
        bool hasSurface = doorId is not null
            || switchId is not null
            || string.Equals(kind, "door", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "switch", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "lever", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "button", StringComparison.OrdinalIgnoreCase);
        double? surfaceMargin = hasSurface
            ? WorldInteraction.SurfaceMarginFor(kind, hasDoor: doorId is not null, hasSwitch: switchId is not null, radius)
            : null;

        List<string> aliases = [];
        if (!string.IsNullOrWhiteSpace(doorId) && !string.Equals(doorId, id, StringComparison.OrdinalIgnoreCase))
        {
            aliases.Add(doorId);
        }

        if (!string.IsNullOrWhiteSpace(switchId) && !string.Equals(switchId, id, StringComparison.OrdinalIgnoreCase))
        {
            aliases.Add(switchId);
        }

        string stateKey = WorldInteractionState.Key(area.QualifiedId, id);
        ConditionSet conds = state.Conditions.TryGetValue(stateKey, out ConditionSet? existingConds)
            ? existingConds
            : new ConditionSet();
        HashSet<string> tags = SystemicDefinitions.ReadTags(item);
        string placeKey = InteractablePlace(area.QualifiedId, id);
        int cellX = (int)Math.Floor(px);
        int cellY = (int)Math.Floor(py);

        ResolvedEntity resolved = new()
        {
            Place = EntityPlace.Custom(placeKey, areaId: area.QualifiedId, targetId: id, x: cellX, y: cellY),
            Name = name,
            Kind = kind,
            DisplayToken = id,
            DefinitionId = stateKey,
            LocalId = id,
            Tags = tags,
            Conditions = conds,
            AreaId = area.QualifiedId,
            X = cellX,
            Y = cellY,
            WorldX = px,
            WorldY = py,
            WorldZ = aimZ,
            CommitConditions = updated =>
            {
                if (updated.Count > 0)
                {
                    state.Conditions[stateKey] = updated;
                }
                else
                {
                    state.Conditions.Remove(stateKey);
                }
            },
        };

        return CoreTargetHelpers.WrapResolved(
            resolved,
            aliases: aliases,
            concealed: concealed,
            extents: (radius, radius, height),
            positionIsCenter: true,
            surfaceMargin: surfaceMargin);
    }

    private static WorldTarget? ResolveDoor(CampaignRunner runner, Definition area, WorldInteractionState state, string doorKey)
    {
        HashSet<string> boundDoors = CollectBoundDoors(area);
        if (PlaceMeshDomain.HasPlaceMesh(area))
        {
            CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
            if (!boundDoors.Contains(doorKey) && mesh.Doors.TryGetValue(doorKey, out PlaceDoorDef? door))
            {
                PlaceMeshAreaState pmArea = PlaceMeshDomain.StateOf(runner.State.Domains).Area(area.QualifiedId);
                return BuildPlaceMeshDoorTarget(area, state, mesh, door, pmArea);
            }
        }

        if (area.Json.TryGetProperty("map", out _))
        {
            foreach (WorldTarget candidate in EnumerateClosedMapDoorTargets(runner, area, state, boundDoors))
            {
                if (string.Equals(candidate.LocalId, doorKey, StringComparison.OrdinalIgnoreCase)
                    || candidate.Aliases.Any(a => string.Equals(a, doorKey, StringComparison.OrdinalIgnoreCase)))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static WorldTarget? BuildPlaceMeshDoorTarget(
        Definition area,
        WorldInteractionState state,
        CompiledPlaceMesh mesh,
        PlaceDoorDef door,
        PlaceMeshAreaState pmArea)
    {
        if (!WorldInteraction.TryDoorBoundsTales(mesh, door, pmArea, out SpatialVec3 center, out double radius, out double halfX, out double halfY, out double height))
        {
            return null;
        }

        string placeKey = DoorPlace(area.QualifiedId, door.Id);
        ConditionSet conds = state.Conditions.TryGetValue(placeKey, out ConditionSet? existing)
            ? existing
            : new ConditionSet();
        int cellX = (int)Math.Floor(center.X);
        int cellY = (int)Math.Floor(center.Y);
        double effRadius = Math.Max(0.4, radius);
        double surfaceMargin = WorldInteraction.SurfaceMarginFor("door", hasDoor: true, hasSwitch: false, effRadius);

        ResolvedEntity resolved = new()
        {
            Place = EntityPlace.Custom(placeKey, areaId: area.QualifiedId, targetId: door.Id, x: cellX, y: cellY),
            Name = $"Door ({door.Id})",
            Kind = "door",
            DisplayToken = door.Id,
            DefinitionId = placeKey,
            LocalId = door.Id,
            Tags = new HashSet<string>(["door"], StringComparer.OrdinalIgnoreCase),
            Conditions = conds,
            AreaId = area.QualifiedId,
            X = cellX,
            Y = cellY,
            WorldX = center.X,
            WorldY = center.Y,
            WorldZ = center.Z,
            CommitConditions = updated =>
            {
                if (updated.Count > 0)
                {
                    state.Conditions[placeKey] = updated;
                }
                else
                {
                    state.Conditions.Remove(placeKey);
                }
            },
        };

        return CoreTargetHelpers.WrapResolved(
            resolved,
            extents: (Math.Max(0.2, halfX), Math.Max(0.2, halfY), Math.Max(0.4, height)),
            positionIsCenter: true,
            surfaceMargin: surfaceMargin);
    }

    private static IEnumerable<WorldTarget> EnumerateClosedMapDoorTargets(
        CampaignRunner runner,
        Definition area,
        WorldInteractionState state,
        HashSet<string> boundDoors)
    {
        ContinuousAreaConfig config = ContinuousAreaConfig.Read(area);
        AreaMap map = runner.Grid.Map(area);
        AreaVoxels? voxels = area.Json.TryGetProperty("voxels", out _)
            ? AreaVoxels.Read(area, "", map.Width, map.Height)
            : null;
        HashSet<AreaEdge> seenEdges = [];
        for (int cy = 0; cy < map.Height; cy++)
        {
            for (int cx = 0; cx < map.Width; cx++)
            {
                Facing[] dirs = (cx == map.Width - 1, cy == map.Height - 1) switch
                {
                    (true, true) => [Facing.North, Facing.West, Facing.South, Facing.East],
                    (true, false) => [Facing.North, Facing.West, Facing.East],
                    (false, true) => [Facing.North, Facing.West, Facing.South],
                    _ => [Facing.North, Facing.West],
                };
                foreach (Facing dir in dirs)
                {
                    AreaEdge canonical = new AreaEdge(cx, cy, dir).Canonical;
                    if (!seenEdges.Add(canonical))
                    {
                        continue;
                    }

                    Edge edge = runner.Grid.BaseEdgeFor(area, map, canonical.X, canonical.Y, canonical.Facing);
                    string edgeKey = runner.State.EdgeKey(area, canonical);
                    bool isDoor = edge == Edge.Door
                        || (edge == Edge.Secret && runner.State.FoundSecrets.Contains(edgeKey));
                    if (!isDoor || runner.State.OpenedDoors.Contains(edgeKey))
                    {
                        continue;
                    }

                    (string? descId, _, _, _) = runner.Doors.DescribeEdge(area, canonical);
                    string id = descId ?? $"map_door_{canonical.X}_{canonical.Y}_{Facings.Name(canonical.Facing)}";
                    if (boundDoors.Contains(id) || boundDoors.Contains(canonical.Key))
                    {
                        continue;
                    }

                    double floorZ = voxels is not null
                        ? (double)voxels.At(canonical.X, canonical.Y).Floor / voxels.Resolution
                        : 0.0;
                    double doorHeight = voxels is not null
                        ? (double)voxels.DoorHeight / voxels.Resolution
                        : 1.8;
                    double centerZ = floorZ + Math.Min(config.EyeHeight, doorHeight * 0.5);
                    (double dx, double dy) = canonical.Facing switch
                    {
                        Facing.North => (canonical.X + 0.5, (double)canonical.Y),
                        Facing.South => (canonical.X + 0.5, canonical.Y + 1.0),
                        Facing.West => ((double)canonical.X, canonical.Y + 0.5),
                        _ => (canonical.X + 1.0, canonical.Y + 0.5),
                    };

                    string placeKey = DoorPlace(area.QualifiedId, canonical.Key);
                    ConditionSet conds = state.Conditions.TryGetValue(placeKey, out ConditionSet? existing)
                        ? existing
                        : new ConditionSet();
                    List<string> aliases = [];
                    if (descId is not null)
                    {
                        aliases.Add(descId);
                    }

                    if (!string.Equals(id, canonical.Key, StringComparison.OrdinalIgnoreCase) && !aliases.Contains(id))
                    {
                        aliases.Add(id);
                    }

                    ResolvedEntity resolved = new()
                    {
                        Place = EntityPlace.Custom(placeKey, areaId: area.QualifiedId, targetId: canonical.Key, x: canonical.X, y: canonical.Y),
                        Name = descId is not null ? $"Door ({descId})" : "Door",
                        Kind = "door",
                        DisplayToken = descId ?? canonical.Key,
                        DefinitionId = placeKey,
                        LocalId = canonical.Key,
                        Tags = new HashSet<string>(["door"], StringComparer.OrdinalIgnoreCase),
                        Conditions = conds,
                        AreaId = area.QualifiedId,
                        X = canonical.X,
                        Y = canonical.Y,
                        WorldX = dx,
                        WorldY = dy,
                        WorldZ = centerZ,
                        CommitConditions = updated =>
                        {
                            if (updated.Count > 0)
                            {
                                state.Conditions[placeKey] = updated;
                            }
                            else
                            {
                                state.Conditions.Remove(placeKey);
                            }
                        },
                    };

                    double surfaceMargin = WorldInteraction.SurfaceMarginFor("door", hasDoor: true, hasSwitch: false, 0.5);
                    yield return CoreTargetHelpers.WrapResolved(
                        resolved,
                        aliases: aliases,
                        extents: (0.5, 0.5, doorHeight),
                        positionIsCenter: true,
                        surfaceMargin: surfaceMargin);
                }
            }
        }
    }

    private static WorldTarget? BuildPickupTarget(CampaignRunner runner, WorldInteractionState state, DroppedPickup pickup, EntityPlace parsed)
    {
        ItemCopy? leaf = StimulusEngine.FollowContainerPath(pickup.Copy, parsed.ContainerPath);
        if (leaf is null)
        {
            return null;
        }

        RuleSet rules = runner.Rules;
        bool isRoot = parsed.ContainerPath.Count == 0;
        HashSet<string> tags = SystemicDefinitions.ReadTags(leaf.Item.Json);
        int cellX = (int)Math.Floor(pickup.X);
        int cellY = (int)Math.Floor(pickup.Y);
        List<string> aliases = [];
        if (isRoot)
        {
            if (!string.Equals(leaf.Item.QualifiedId, pickup.Id, StringComparison.OrdinalIgnoreCase))
            {
                aliases.Add(leaf.Item.QualifiedId);
            }

            if (!string.Equals(leaf.Item.Id, pickup.Id, StringComparison.OrdinalIgnoreCase) && !aliases.Contains(leaf.Item.Id))
            {
                aliases.Add(leaf.Item.Id);
            }
        }

        DroppedPickup? FindLive() => state.DroppedPickups.FirstOrDefault(p =>
            string.Equals(p.AreaId, pickup.AreaId, StringComparison.Ordinal)
            && string.Equals(p.Id, pickup.Id, StringComparison.Ordinal));

        ResolvedEntity resolved = new()
        {
            Place = parsed,
            Name = isRoot ? pickup.Name : leaf.DisplayName,
            Kind = isRoot ? "pickup" : "item",
            DisplayToken = isRoot ? pickup.Id : leaf.DisplayName,
            DefinitionId = leaf.Item.QualifiedId,
            LocalId = isRoot ? pickup.Id : leaf.Item.Id,
            Definition = leaf.Item,
            ItemCopy = leaf,
            Tags = tags,
            Conditions = leaf.CopyConditionSet(),
            AreaId = pickup.AreaId,
            X = cellX,
            Y = cellY,
            WorldX = pickup.X,
            WorldY = pickup.Y,
            WorldZ = pickup.Z,
            CommitConditions = updated =>
            {
                if (FindLive() is DroppedPickup live)
                {
                    live.Copy = StimulusEngine.ReplaceAtContainerPath(live.Copy, parsed.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                }
            },
            UpdateItemCopy = updater =>
            {
                if (FindLive() is not DroppedPickup live)
                {
                    return false;
                }

                live.Copy = StimulusEngine.ReplaceAtContainerPath(live.Copy, parsed.ContainerPath, updater);
                return true;
            },
            TransformInto = targetId =>
            {
                if (FindLive() is not DroppedPickup live || rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem)
                {
                    return false;
                }

                live.Copy = StimulusEngine.ReplaceAtContainerPath(live.Copy, parsed.ContainerPath, _ => ItemCopy.Default(nextItem));
                return true;
            },
        };

        return CoreTargetHelpers.WrapResolved(
            resolved,
            aliases: aliases,
            extents: (0.35, 0.35, 0.35));
    }

    private static HashSet<string> CollectBoundDoors(Definition area)
    {
        HashSet<string> bound = new(StringComparer.OrdinalIgnoreCase);
        if (area.Json.TryGetProperty("interactables", out JsonElement listEl) && listEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in listEl.EnumerateArray())
            {
                if (item.TryGetProperty("door", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dEl.GetString()))
                {
                    bound.Add(dEl.GetString()!);
                }
            }
        }

        return bound;
    }

    private static bool TrySplitAreaTarget(string rest, out string areaId, out string targetId)
    {
        areaId = "";
        targetId = "";
        int at = rest.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at >= rest.Length - 1)
        {
            return false;
        }

        areaId = rest[..at];
        targetId = rest[(at + 1)..];
        return true;
    }
}
