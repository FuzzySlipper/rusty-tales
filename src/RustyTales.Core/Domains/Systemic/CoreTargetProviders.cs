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

internal static class CoreTargetHelpers
{
    public static WorldTarget WrapResolved(
        ResolvedEntity resolved,
        IReadOnlyList<string>? aliases = null,
        bool concealed = false,
        (double HalfX, double HalfY, double Height)? extents = null,
        bool positionIsCenter = false,
        double? surfaceMargin = null)
    {
        WorldPoint? pos = null;
        if (resolved.AreaId is string areaId)
        {
            if (resolved.WorldX is double wx && resolved.WorldY is double wy)
            {
                pos = new WorldPoint(areaId, wx, wy, resolved.WorldZ ?? 0.0);
            }
            else if (resolved.X is int x && resolved.Y is int y)
            {
                pos = new WorldPoint(areaId, x, y, 0.0);
            }
        }

        return new WorldTarget
        {
            Place = resolved.Place.Key,
            Name = resolved.Name,
            Kind = resolved.Kind,
            DisplayToken = resolved.DisplayToken ?? resolved.LocalId ?? resolved.Name,
            LocalId = resolved.LocalId,
            Aliases = aliases ?? [],
            DefinitionId = resolved.DefinitionId,
            AreaId = resolved.AreaId,
            Position = pos,
            Extents = extents,
            PositionIsCenter = positionIsCenter,
            SurfaceMargin = surfaceMargin,
            Tags = resolved.Tags,
            Concealed = concealed,
            OwnerPayload = resolved,
        };
    }

    public static (double X, double Y, double Z, double Radius, double Height) ResolveObjectWorldPose(
        CampaignRunner runner,
        Definition area,
        JsonElement objJson,
        WorldObjectState? objState,
        int ox,
        int oy)
    {
        double radius = objJson.ValueKind == JsonValueKind.Object
            && objJson.TryGetProperty("radius", out JsonElement radEl) && radEl.ValueKind == JsonValueKind.Number
            ? Math.Max(0.05, radEl.GetDouble())
            : 0.45;
        double height = objJson.ValueKind == JsonValueKind.Object
            && objJson.TryGetProperty("height", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.Number
            ? Math.Max(0.05, hEl.GetDouble())
            : 0.9;

        if (objState?.X is null
            && objState?.Y is null
            && objJson.ValueKind == JsonValueKind.Object
            && objJson.TryGetProperty("pos", out JsonElement posEl)
            && posEl.ValueKind == JsonValueKind.Array
            && posEl.GetArrayLength() == 3)
        {
            return (posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble(), radius, height);
        }

        double wx = ox + 0.5;
        double wy = oy + 0.5;
        double wz = runner.World.Ground(new WorldPoint(area.QualifiedId, wx, wy));
        return (wx, wy, wz, radius, height);
    }

    public static (double X, double Y, double Z) ResolveActorWorldPose(
        CampaignRunner runner,
        Definition area,
        string actorId,
        int ax,
        int ay)
    {
        if (StimulusEngine.TryFindAreaActor(area, actorId, out JsonElement actorJson)
            && actorJson.TryGetProperty("pos", out JsonElement posEl)
            && posEl.ValueKind == JsonValueKind.Array
            && posEl.GetArrayLength() == 3)
        {
            int anchorX = actorJson.TryGetProperty("at", out JsonElement atEl) && atEl.GetArrayLength() >= 2
                ? atEl[0].GetInt32()
                : (int)Math.Floor(posEl[0].GetDouble());
            int anchorY = actorJson.TryGetProperty("at", out JsonElement atEl2) && atEl2.GetArrayLength() >= 2
                ? atEl2[1].GetInt32()
                : (int)Math.Floor(posEl[1].GetDouble());
            if (ax == anchorX && ay == anchorY)
            {
                return (posEl[0].GetDouble(), posEl[1].GetDouble(), posEl[2].GetDouble());
            }
        }

        double wx = ax + 0.5;
        double wy = ay + 0.5;
        double wz = runner.World.Ground(new WorldPoint(area.QualifiedId, wx, wy));
        return (wx, wy, wz);
    }

    public static IEnumerable<string> EnumerateNestedItemPlaces(EntityPlace parent, ItemCopy copy)
    {
        for (int i = 0; i < copy.Contents.Count; i++)
        {
            if (copy.Contents[i] is not null)
            {
                yield return StimulusEngine.ChildItemPlace(parent, i).Key;
            }
        }
    }

    public static IEnumerable<string> EnumerateItemTreeConditionPlaces(ItemCopy root, Func<IReadOnlyList<int>, EntityPlace> placeOf)
    {
        if (root.Conditions.Count > 0)
        {
            yield return placeOf([]).Key;
        }

        Stack<(ItemCopy Copy, List<int> Path)> stack = new();
        stack.Push((root, []));
        while (stack.Count > 0)
        {
            (ItemCopy current, List<int> path) = stack.Pop();
            for (int slot = 0; slot < current.Contents.Count; slot++)
            {
                if (current.Contents[slot] is ItemCopy child)
                {
                    List<int> childPath = [.. path, slot];
                    if (child.Conditions.Count > 0)
                    {
                        yield return placeOf(childPath).Key;
                    }

                    if (child.Contents.Count > 0)
                    {
                        stack.Push((child, childPath));
                    }
                }
            }
        }
    }

    public static (double X, double Y, double Z) PartyWorldCoords(CampaignRunner runner)
    {
        if (ContinuousWorldDomain.IsActive(runner.State)
            && ContinuousWorldDomain.Find(runner.State.Domains) is ContinuousPoseState pose)
        {
            return (pose.X, pose.Y, pose.Z);
        }

        return (runner.State.X, runner.State.Y, 0.0);
    }

    /// <summary>
    /// Returns the live grid cell and world coordinates of party member <paramref name="memberIndex"/>,
    /// reading their physical companion body when tactics companions are active in the current area.
    /// </summary>
    /// <summary>Where <paramref name="carrier"/>'s things are: with the party (the shared pack, for no one), or where their defeated body lies; null for anyone else's.</summary>
    public static (string Area, int CellX, int CellY, double WorldX, double WorldY, double WorldZ)? CarriedAt(CampaignContext context, Character? carrier)
    {
        CampaignState state = context.Campaign;
        int member = carrier is null ? -1 : state.Party.IndexOf(carrier);
        if (carrier is null || member >= 0)
        {
            (int cellX, int cellY, double x, double y, double z) = PartyMemberWorldLocation(context, member);
            return (state.Area.QualifiedId, cellX, cellY, x, y, z);
        }

        if (Tactics.TacticsDomain.Find(context.State)?.FallenWith(carrier.Id) is not Tactics.FallenBody fallen)
        {
            return null;
        }

        SpatialVec3 at = fallen.Position;
        return (fallen.Area, (int)Math.Floor(at.X), (int)Math.Floor(at.Y), at.X, at.Y, at.Z);
    }

    public static (int CellX, int CellY, double WorldX, double WorldY, double WorldZ) PartyMemberWorldLocation(CampaignContext campaign, int memberIndex)
    {
        CampaignRunner runner = campaign.Runner;
        CampaignState state = runner.State;
        if (Domains.Tactics.TacticsDomain.Find(campaign.State) is Domains.Tactics.TacticsState tactics
            && Domains.Tactics.TacticalWorld.OpenReadOnlyForArea(campaign, state.Area.QualifiedId, tactics.Now(state.Clock)) is Domains.Tactics.TacticalWorld world
            && world.CompanionsActive)
        {
            foreach (Domains.Tactics.TacticalBody body in world.Bodies)
            {
                Domains.Tactics.BodyPlacement? placement = world.Setup.ResolvePlacement(body.Id, tactics, state.Party);
                if (placement is null)
                {
                    continue;
                }

                bool matches = (placement.Party && memberIndex == world.ActiveLeaderIndex)
                    || (placement.CompanionId is string companionId && companionId == state.Party[memberIndex].Id);
                if (!matches)
                {
                    continue;
                }

                SpatialVec3 pos = world.WorldPosOf(body);
                if (world.IsContinuous)
                {
                    return ((int)Math.Floor(pos.X), (int)Math.Floor(pos.Y), pos.X, pos.Y, pos.Z);
                }

                return (body.X, body.Y, body.X, body.Y, 0.0);
            }
        }

        (double wx, double wy, double wz) = PartyWorldCoords(runner);
        return (state.X, state.Y, wx, wy, wz);
    }
}

/// <summary>
/// Registered by <see cref="PartyDomain"/> for canonical <c>character:&lt;id&gt;</c> targets: anyone in the campaign,
/// where they are (a party member where the party is, a body's member where the body is or fell, else nowhere).
/// </summary>
internal sealed class CharacterTargetProvider : IWorldTargetProvider
{
    /// <summary>The kind every character is as a target, whoever they are with.</summary>
    public const string Kind = "character";

    public string Id => "characters";

    public IReadOnlyList<string> Prefixes => ["character"];

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        if (!EntityPlace.TryParse(place, out EntityPlace? parsed) || parsed?.Kind != EntityPlaceKind.PartyMember)
        {
            return null;
        }

        CampaignContext campaign = CampaignContext.Of(context);
        CampaignRunner runner = campaign.Runner;
        CampaignState state = runner.State;
        if (parsed.CharacterId is not string characterId || state.Characters.AllCharacters.Find(characterId) is not Character member)
        {
            return null;
        }

        int memberIndex = state.Party.IndexOf(member);
        if (memberIndex < 0 && Tactics.TacticsTargetProvider.MemberTarget(campaign, member) is WorldTarget onMap)
        {
            return onMap;
        }

        // On a journey the party is on no map: its own conditions go on, and what burns where it set out can't reach it.
        bool here = memberIndex >= 0 && !runner.PartyAway;
        Creature creature = member.ToLiveCreature(member.Name);
        HashSet<string> tags = StimulusEngine.CollectCreatureTags(creature);
        (int cellX, int cellY, double wx, double wy, double wz) = memberIndex >= 0
            ? CoreTargetHelpers.PartyMemberWorldLocation(campaign, memberIndex)
            : default;
        // Whoever the party is fighting goes by what the party knows them as.
        string name = memberIndex < 0 && runner.Fights.FighterOf(member) is Combat.Combatant fighter ? fighter.DisplayName : member.Name;
        ResolvedEntity resolved = new()
        {
            Place = parsed,
            Name = name,
            Kind = Kind,
            DisplayToken = name,
            LocalId = memberIndex >= 0 ? (memberIndex + 1).ToString() : member.Id,
            Character = member,
            Creature = creature,
            Tags = tags,
            Conditions = member.ActiveConditions,
            AreaId = here ? state.Area.QualifiedId : null,
            X = here ? cellX : null,
            Y = here ? cellY : null,
            WorldX = here ? wx : null,
            WorldY = here ? wy : null,
            WorldZ = here ? wz : null,
            ApplyTrackDamage = memberIndex >= 0 && state.PendingCombat is null
                && Tactics.TacticsArea.Find(runner.Rules, state.Area.QualifiedId) is Tactics.TacticsArea { Party: not null }
                ? TrackDamageIn(state.Area.QualifiedId, member)
                : null,
        };
        (double HalfX, double HalfY, double Height)? partyExtents = null;
        if (memberIndex >= 0 && ContinuousAreaConfig.IsContinuous(state.Area))
        {
            ContinuousAreaConfig cfg = runner.Continuous.ConfigOf(state.Area);
            partyExtents = (cfg.BodyRadius, cfg.BodyRadius, cfg.BodyHeight);
        }

        return CoreTargetHelpers.WrapResolved(resolved, extents: partyExtents);
    }

    /// <summary>Damages <paramref name="member"/> where it stands in the tactical area <paramref name="areaId"/>, as a hit there would.</summary>
    public static Func<CampaignRunner, Definition, decimal, string, DiceRoller, List<PlayFact>, bool> TrackDamageIn(string areaId, Character member) =>
        (runner, track, flooredAmount, stimulusId, dice, facts) =>
        {
            CampaignContext context = new(runner, dice, facts);
            long nowMs = Tactics.TacticsDomain.Find(runner.State.Domains)?.Now(runner.State.Clock) ?? runner.State.Clock.PresentMs;
            return Tactics.TacticalWorld.OpenForArea(context, areaId, nowMs)?.ApplyStimulusTrackDamage(member, track, flooredAmount, stimulusId) == true;
        };

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignState state = campaign.Campaign;
        if (!string.Equals(state.Area.QualifiedId, areaId, StringComparison.Ordinal))
        {
            yield break;
        }

        for (int i = 0; i < state.Party.Count; i++)
        {
            if (Combat.DefeatedRule.Holds(campaign.Rules, state.Party[i]))
            {
                continue;
            }

            if (Resolve(context, EntityPlace.PartyMember(state.Party[i].Id).Key) is WorldTarget target)
            {
                yield return target;
            }
        }
    }

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        CampaignState state = CampaignContext.Of(context).Campaign;
        foreach (Character character in state.Characters.AllCharacters.All)
        {
            if (character.ActiveConditions.Count > 0)
            {
                yield return EntityPlace.PartyMember(character.Id).Key;
            }
        }
    }

    /// <summary>What someone lying in a defeated body wears and carries, which anyone can reach.</summary>
    public IEnumerable<string> EnumerateChildren(DomainContext context, string place)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return EntityPlace.TryParse(place, out EntityPlace? parsed)
            && parsed?.CharacterId is string id
            && Tactics.TacticsDomain.Find(context.State)?.Lying(campaign.Campaign).FirstOrDefault(lying => lying.Who.Id == id).Who is Character fallen
                ? ItemPlaceResolver.EnumerateCarried(campaign.Rules, fallen).Select(item => item.Place.Key)
                : [];
    }
}

/// <summary>Registered by <see cref="EquipmentDomain"/> for <c>worn:&lt;member&gt;:&lt;slot&gt;:&lt;pos&gt;[/...]</c> item copies.</summary>
internal sealed class WornItemTargetProvider : IWorldTargetProvider
{
    public string Id => "equipment.worn";

    public IReadOnlyList<string> Prefixes => ["worn"];

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        if (!EntityPlace.TryParse(place, out EntityPlace? parsed) || parsed?.Kind != EntityPlaceKind.WornItem)
        {
            return null;
        }

        CampaignRunner runner = CampaignContext.Of(context).Runner;
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;
        if (parsed.CharacterId is not string characterId || state.Characters.AllCharacters.Find(characterId) is not Character member)
        {
            return null;
        }

        int equipIdx = StimulusEngine.FindWornEquipIndex(rules, member, parsed.Slot!, parsed.SlotPosition);
        if (equipIdx < 0)
        {
            return null;
        }

        ItemCopy root = member.Equipment.CopyAt(equipIdx);
        ItemCopy? leaf = StimulusEngine.FollowContainerPath(root, parsed.ContainerPath);
        if (leaf is null)
        {
            return null;
        }

        (string Area, int CellX, int CellY, double WorldX, double WorldY, double WorldZ)? at = CoreTargetHelpers.CarriedAt(CampaignContext.Of(context), member);
        ResolvedEntity resolved = new()
        {
            Place = parsed,
            Name = leaf.DisplayName,
            Kind = "item",
            DisplayToken = leaf.DisplayName,
            DefinitionId = leaf.Item.QualifiedId,
            LocalId = leaf.Item.Id,
            Definition = leaf.Item,
            ItemCopy = leaf,
            Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
            Conditions = leaf.CopyConditionSet(),
            AreaId = at?.Area,
            X = at?.CellX,
            Y = at?.CellY,
            WorldX = at?.WorldX,
            WorldY = at?.WorldY,
            WorldZ = at?.WorldZ,
            CommitConditions = updated =>
            {
                int curIdx = StimulusEngine.FindWornEquipIndex(rules, member, parsed.Slot!, parsed.SlotPosition);
                if (curIdx >= 0)
                {
                    ItemCopy currentRoot = member.Equipment.CopyAt(curIdx);
                    ItemCopy replaced = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                    member.Equipment.SetCopy(curIdx, replaced);
                }
            },
            UpdateItemCopy = updater =>
            {
                int curIdx = StimulusEngine.FindWornEquipIndex(rules, member, parsed.Slot!, parsed.SlotPosition);
                if (curIdx < 0)
                {
                    return false;
                }

                ItemCopy currentRoot = member.Equipment.CopyAt(curIdx);
                ItemCopy replaced = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, updater);
                member.Equipment.SetCopy(curIdx, replaced);
                return true;
            },
            TransformInto = targetId =>
            {
                int curIdx = StimulusEngine.FindWornEquipIndex(rules, member, parsed.Slot!, parsed.SlotPosition);
                if (curIdx < 0 || rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem)
                {
                    return false;
                }

                ItemCopy currentRoot = member.Equipment.CopyAt(curIdx);
                ItemCopy replaced = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, _ => ItemCopy.Default(nextItem));
                member.Equipment.SetCopy(curIdx, replaced);
                return true;
            },
        };
        return CoreTargetHelpers.WrapResolved(resolved);
    }

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId) => [];

    public IEnumerable<string> EnumerateChildren(DomainContext context, string place)
    {
        if (Resolve(context, place)?.OwnerPayload is ResolvedEntity { ItemCopy: ItemCopy copy, Place: EntityPlace ep } && copy.Contents.Count > 0)
        {
            return CoreTargetHelpers.EnumerateNestedItemPlaces(ep, copy);
        }

        return [];
    }

    public string? ParentOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep is not null
            ? StimulusEngine.ParentContainerPlace(ep)?.Key
            : null;

    public string? HolderOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep?.Kind == EntityPlaceKind.WornItem && ep.CharacterId is string id
            ? EntityPlace.PartyMember(id).Key
            : null;

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignState state = campaign.Campaign;
        RuleSet rules = campaign.Rules;
        foreach (Character member in state.Characters.AllCharacters.All)
        {
            Dictionary<string, int> slotCounts = new(StringComparer.Ordinal);
            for (int e = 0; e < member.Equipment.Count; e++)
            {
                ItemCopy copy = member.Equipment.CopyAt(e);
                string slot = StimulusEngine.SlotOfItem(rules, copy.Item);
                int pos = slotCounts.GetValueOrDefault(slot);
                slotCounts[slot] = pos + 1;
                foreach (string key in CoreTargetHelpers.EnumerateItemTreeConditionPlaces(copy, path => EntityPlace.WornItem(member.Id, slot, pos, path)))
                {
                    yield return key;
                }
            }
        }
    }
}

/// <summary>Registered by <see cref="PackDomain"/> for <c>pack:&lt;member&gt;:&lt;cell&gt;[/...]</c> item copies.</summary>
internal sealed class PackItemTargetProvider : IWorldTargetProvider
{
    public string Id => "pack.items";

    public IReadOnlyList<string> Prefixes => ["pack", "stash"];

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        if (!EntityPlace.TryParse(place, out EntityPlace? parsed) || parsed?.Kind != EntityPlaceKind.PackItem)
        {
            return null;
        }

        CampaignRunner runner = CampaignContext.Of(context).Runner;
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;
        Character? member = parsed.CharacterId is string id ? state.Characters.AllCharacters.Find(id) : null;
        Pack? pack = parsed.IsStash
            ? (parsed.PartyId == state.Characters.Id ? state.Inventory : null)
            : member?.Pack;
        if (pack is null || pack.CopyAt(parsed.Index) is not ItemCopy root)
        {
            return null;
        }

        ItemCopy? leaf = StimulusEngine.FollowContainerPath(root, parsed.ContainerPath);
        if (leaf is null)
        {
            return null;
        }

        (string Area, int CellX, int CellY, double WorldX, double WorldY, double WorldZ)? at = CoreTargetHelpers.CarriedAt(CampaignContext.Of(context), member);
        ResolvedEntity resolved = new()
        {
            Place = parsed,
            Name = leaf.DisplayName,
            Kind = "item",
            DisplayToken = leaf.DisplayName,
            DefinitionId = leaf.Item.QualifiedId,
            LocalId = leaf.Item.Id,
            Definition = leaf.Item,
            ItemCopy = leaf,
            Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
            Conditions = leaf.CopyConditionSet(),
            AreaId = at?.Area,
            X = at?.CellX,
            Y = at?.CellY,
            WorldX = at?.WorldX,
            WorldY = at?.WorldY,
            WorldZ = at?.WorldZ,
            CommitConditions = updated =>
            {
                if (pack.CopyAt(parsed.Index) is ItemCopy currentRoot)
                {
                    ItemCopy replaced = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                    pack.Put(parsed.Index, replaced);
                }
            },
            UpdateItemCopy = updater =>
            {
                if (pack.CopyAt(parsed.Index) is not ItemCopy currentRoot)
                {
                    return false;
                }

                ItemCopy replaced = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, updater);
                pack.Put(parsed.Index, replaced);
                return true;
            },
            TransformInto = targetId =>
            {
                if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem || pack.CopyAt(parsed.Index) is not ItemCopy currentRoot)
                {
                    return false;
                }

                ItemCopy replaced = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, _ => ItemCopy.Default(nextItem));
                pack.Put(parsed.Index, replaced);
                return true;
            },
        };
        return CoreTargetHelpers.WrapResolved(resolved);
    }

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId) => [];

    public IEnumerable<string> EnumerateChildren(DomainContext context, string place)
    {
        if (Resolve(context, place)?.OwnerPayload is ResolvedEntity { ItemCopy: ItemCopy copy, Place: EntityPlace ep } && copy.Contents.Count > 0)
        {
            return CoreTargetHelpers.EnumerateNestedItemPlaces(ep, copy);
        }

        return [];
    }

    public string? ParentOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep is not null
            ? StimulusEngine.ParentContainerPlace(ep)?.Key
            : null;

    public string? HolderOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep?.Kind == EntityPlaceKind.PackItem && ep.CharacterId is string id
            ? EntityPlace.PartyMember(id).Key
            : null;

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        CampaignState state = CampaignContext.Of(context).Campaign;
        foreach (Character member in state.Characters.AllCharacters.All)
        {
            IReadOnlyList<ItemCopy?> cells = member.Pack.CopyCells;
            for (int c = 0; c < cells.Count; c++)
            {
                if (cells[c] is ItemCopy copy)
                {
                    int cc = c;
                    foreach (string key in CoreTargetHelpers.EnumerateItemTreeConditionPlaces(copy, path => EntityPlace.PackItem(member.Id, cc, path)))
                    {
                        yield return key;
                    }
                }
            }
        }

        IReadOnlyList<ItemCopy?> shared = state.Inventory.CopyCells;
        for (int c = 0; c < shared.Count; c++)
        {
            if (shared[c] is ItemCopy copy)
            {
                int cc = c;
                foreach (string key in CoreTargetHelpers.EnumerateItemTreeConditionPlaces(copy, path => EntityPlace.StashItem(state.Characters.Id, cc, path)))
                {
                    yield return key;
                }
            }
        }
    }
}

/// <summary>Registered by <see cref="VaultDomain"/> for <c>vault:&lt;cell&gt;[/...]</c> item copies.</summary>
internal sealed class VaultItemTargetProvider : IWorldTargetProvider
{
    public string Id => "vault.items";

    public IReadOnlyList<string> Prefixes => ["vault"];

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        if (!EntityPlace.TryParse(place, out EntityPlace? parsed) || parsed?.Kind != EntityPlaceKind.VaultItem)
        {
            return null;
        }

        CampaignRunner runner = CampaignContext.Of(context).Runner;
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;
        VaultState? vault = state.Domains.Find(VaultDomain.Section);
        if (vault is null || parsed.Index < 0 || parsed.Index >= vault.Stored.CopyCells.Count
            || vault.Stored.CopyAt(parsed.Index) is not ItemCopy root)
        {
            return null;
        }

        ItemCopy? leaf = StimulusEngine.FollowContainerPath(root, parsed.ContainerPath);
        if (leaf is null)
        {
            return null;
        }

        ResolvedEntity resolved = new()
        {
            Place = parsed,
            Name = leaf.DisplayName,
            Kind = "item",
            DisplayToken = leaf.DisplayName,
            DefinitionId = leaf.Item.QualifiedId,
            LocalId = leaf.Item.Id,
            Definition = leaf.Item,
            ItemCopy = leaf,
            Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
            Conditions = leaf.CopyConditionSet(),
            CommitConditions = updated =>
            {
                if (parsed.Index < vault.Stored.CopyCells.Count && vault.Stored.CopyAt(parsed.Index) is ItemCopy currentRoot)
                {
                    ItemCopy replaced = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                    vault.Stored.Put(parsed.Index, replaced);
                }
            },
            UpdateItemCopy = updater =>
            {
                if (parsed.Index >= vault.Stored.CopyCells.Count || vault.Stored.CopyAt(parsed.Index) is not ItemCopy currentRoot)
                {
                    return false;
                }

                ItemCopy replaced = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, updater);
                vault.Stored.Put(parsed.Index, replaced);
                return true;
            },
            TransformInto = targetId =>
            {
                if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem
                    || parsed.Index >= vault.Stored.CopyCells.Count
                    || vault.Stored.CopyAt(parsed.Index) is not ItemCopy currentRoot)
                {
                    return false;
                }

                ItemCopy replaced = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, _ => ItemCopy.Default(nextItem));
                vault.Stored.Put(parsed.Index, replaced);
                return true;
            },
        };
        return CoreTargetHelpers.WrapResolved(resolved);
    }

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId) => [];

    public IEnumerable<string> EnumerateChildren(DomainContext context, string place)
    {
        if (Resolve(context, place)?.OwnerPayload is ResolvedEntity { ItemCopy: ItemCopy copy, Place: EntityPlace ep } && copy.Contents.Count > 0)
        {
            return CoreTargetHelpers.EnumerateNestedItemPlaces(ep, copy);
        }

        return [];
    }

    public string? ParentOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep is not null
            ? StimulusEngine.ParentContainerPlace(ep)?.Key
            : null;

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        if (CampaignContext.Of(context).Campaign.Domains.Find(VaultDomain.Section) is not VaultState vault)
        {
            yield break;
        }

        IReadOnlyList<ItemCopy?> cells = vault.Stored.CopyCells;
        for (int c = 0; c < cells.Count; c++)
        {
            if (cells[c] is ItemCopy copy)
            {
                int cc = c;
                foreach (string key in CoreTargetHelpers.EnumerateItemTreeConditionPlaces(copy, path => EntityPlace.VaultItem(cc, path)))
                {
                    yield return key;
                }
            }
        }
    }
}

/// <summary>Registered by <see cref="FeaturesDomain"/> for <c>object:&lt;area&gt;@&lt;id&gt;</c> and <c>objitem:&lt;area&gt;@&lt;id&gt;:&lt;idx&gt;[/...]</c>.</summary>
internal sealed class AreaObjectTargetProvider : IWorldTargetProvider
{
    public string Id => "features.objects";

    public IReadOnlyList<string> Prefixes => ["object", "objitem"];

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        if (!EntityPlace.TryParse(place, out EntityPlace? parsed) || parsed is null)
        {
            return null;
        }

        CampaignRunner runner = CampaignContext.Of(context).Runner;
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;

        if (parsed.Kind == EntityPlaceKind.AreaObject)
        {
            if (parsed.AreaId is null || parsed.TargetId is null
                || rules.Find(DefinitionTypes.Area, parsed.AreaId, out _) is not Definition area)
            {
                return null;
            }

            string key = StimulusEngine.ObjectKey(area.QualifiedId, parsed.TargetId);
            // Check live runtime-spawned DynamicObjects FIRST so a runtime replacement reusing the ID
            // of a destroyed authored object resolves to the live board instance instead of the old Removed marker.
            if (state.Features.DynamicObjects.TryGetValue(key, out DynamicWorldObject? dyn))
            {
                string dynStateKey = $"dyn:{key}";
                state.Features.ObjectStates.TryGetValue(dynStateKey, out WorldObjectState? existingDynState);
                WorldObjectState dynObjState = existingDynState ?? new WorldObjectState();

                HashSet<string> dynTags = new(dyn.Tags, StringComparer.OrdinalIgnoreCase);
                string dynName = dyn.Name;
                Definition? dynTransformedDef = null;
                if (!string.IsNullOrWhiteSpace(dynObjState.TransformedTo))
                {
                    if (rules.Find(DefinitionTypes.Item, dynObjState.TransformedTo, out _, area.Module) is Definition trItem)
                    {
                        dynTransformedDef = trItem;
                        dynName = trItem.Name;
                        dynTags = SystemicDefinitions.ReadTags(trItem.Json);
                    }
                    else
                    {
                        dynName = dynObjState.TransformedTo;
                        dynTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }
                }

                static bool HasPersistedObjectState(WorldObjectState s) =>
                    s.ActiveConditions.Count > 0
                    || !string.IsNullOrWhiteSpace(s.TransformedTo)
                    || s.Values.Count > 0
                    || s.Locked.HasValue
                    || s.Lit.HasValue
                    || s.Contents is { Count: > 0 }
                    || s.X.HasValue
                    || s.Y.HasValue
                    || s.Removed;

                void CommitDynState()
                {
                    if (HasPersistedObjectState(dynObjState))
                    {
                        state.Features.ObjectStates[dynStateKey] = dynObjState;
                    }
                    else
                    {
                        state.Features.ObjectStates.Remove(dynStateKey);
                    }
                }

                bool isDynContinuous = ContinuousAreaConfig.IsContinuous(area);
                double? dynWx = null;
                double? dynWy = null;
                double? dynWz = null;
                (double HalfX, double HalfY, double Height)? dynExtents = null;
                if (isDynContinuous)
                {
                    dynWx = dyn.X + 0.5;
                    dynWy = dyn.Y + 0.5;
                    dynWz = runner.World.Ground(new WorldPoint(area.QualifiedId, dynWx.Value, dynWy.Value));
                    dynExtents = (0.45, 0.45, 0.9);
                }

                ResolvedEntity dynResolved = new()
                {
                    Place = parsed,
                    Name = dynName,
                    Kind = "object",
                    DisplayToken = parsed.TargetId,
                    DefinitionId = dynTransformedDef?.QualifiedId ?? key,
                    LocalId = parsed.TargetId,
                    Definition = dynTransformedDef,
                    Tags = dynTags,
                    Conditions = dynObjState.ActiveConditions,
                    ObjectState = dynObjState,
                    AreaId = area.QualifiedId,
                    X = dyn.X,
                    Y = dyn.Y,
                    WorldX = dynWx,
                    WorldY = dynWy,
                    WorldZ = dynWz,
                    CommitObjectState = CommitDynState,
                    CommitConditions = _ => CommitDynState(),
                    TransformInto = targetId =>
                    {
                        dynObjState.TransformedTo = targetId;
                        CommitDynState();
                        return true;
                    },
                };
                return CoreTargetHelpers.WrapResolved(dynResolved, extents: dynExtents);
            }

            if (!StimulusEngine.TryFindAreaObject(area, parsed.TargetId, out JsonElement objJson))
            {
                return null;
            }

            bool readOnly = context.DiceOrNull is null;
            WorldObjectState objState = readOnly
                ? StimulusEngine.PeekObjectState(state, area, parsed.TargetId, objJson, rules)
                : StimulusEngine.GetOrCreateObjectState(state, area, parsed.TargetId, objJson, rules);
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
                else if (StimulusEngine.TryFindAreaObject(area, objState.TransformedTo, out JsonElement trObj))
                {
                    name = trObj.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                        ? nEl.GetString()!
                        : objState.TransformedTo;
                    tags = SystemicDefinitions.ReadTags(trObj);
                }
                else
                {
                    name = objState.TransformedTo;
                    tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
            }

            List<string> aliases = objJson.TryGetProperty("aliases", out JsonElement alEl) && alEl.ValueKind == JsonValueKind.Array
                ? alEl.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).ToList()
                : [];

            bool isObjContinuous = ContinuousAreaConfig.IsContinuous(area);
            double? objWx = null;
            double? objWy = null;
            double? objWz = null;
            (double HalfX, double HalfY, double Height)? objExtents = null;
            if (isObjContinuous)
            {
                (double rx, double ry, double rz, double rad, double h) = CoreTargetHelpers.ResolveObjectWorldPose(runner, area, objJson, objState, ox, oy);
                objWx = rx;
                objWy = ry;
                objWz = rz;
                ox = (int)Math.Floor(rx);
                oy = (int)Math.Floor(ry);
                objExtents = (rad, rad, h);
            }

            ResolvedEntity resolved = new()
            {
                Place = parsed,
                Name = name,
                Kind = "object",
                DisplayToken = parsed.TargetId,
                DefinitionId = key,
                LocalId = parsed.TargetId,
                Definition = transformedDef,
                ObjectState = objState,
                ObjectJson = objJson,
                Tags = tags,
                Conditions = objState.ActiveConditions,
                AreaId = area.QualifiedId,
                X = ox,
                Y = oy,
                WorldX = objWx,
                WorldY = objWy,
                WorldZ = objWz,
                CommitConditions = _ => StimulusEngine.SyncConditionLighting(objState),
                TransformInto = targetId =>
                {
                    objState.TransformedTo = targetId;
                    objState.ActiveConditions.Clear();
                    StimulusEngine.SyncConditionLighting(objState);
                    return true;
                },
            };
            return CoreTargetHelpers.WrapResolved(resolved, aliases, extents: objExtents);
        }

        if (parsed.Kind == EntityPlaceKind.ObjectItem)
        {
            if (parsed.AreaId is null || parsed.TargetId is null
                || rules.Find(DefinitionTypes.Area, parsed.AreaId, out _) is not Definition area
                || !StimulusEngine.TryFindAreaObject(area, parsed.TargetId, out JsonElement objJson))
            {
                return null;
            }

            bool readOnly = context.DiceOrNull is null;
            WorldObjectState objState = readOnly
                ? StimulusEngine.PeekObjectState(state, area, parsed.TargetId, objJson, rules)
                : StimulusEngine.GetOrCreateObjectState(state, area, parsed.TargetId, objJson, rules);
            if (objState.Removed || objState.Contents is null || parsed.Index < 0 || parsed.Index >= objState.Contents.Count)
            {
                return null;
            }

            ItemCopy root = objState.Contents[parsed.Index];
            ItemCopy? leaf = StimulusEngine.FollowContainerPath(root, parsed.ContainerPath);
            if (leaf is null)
            {
                return null;
            }

            int ox = objState.X ?? objJson.GetProperty("at")[0].GetInt32();
            int oy = objState.Y ?? objJson.GetProperty("at")[1].GetInt32();
            double? itemWx = null;
            double? itemWy = null;
            double? itemWz = null;
            if (ContinuousAreaConfig.IsContinuous(area))
            {
                (double rx, double ry, double rz, _, _) = CoreTargetHelpers.ResolveObjectWorldPose(runner, area, objJson, objState, ox, oy);
                itemWx = rx;
                itemWy = ry;
                itemWz = rz;
                ox = (int)Math.Floor(rx);
                oy = (int)Math.Floor(ry);
            }

            ResolvedEntity resolved = new()
            {
                Place = parsed,
                Name = leaf.DisplayName,
                Kind = "item",
                DisplayToken = leaf.DisplayName,
                DefinitionId = leaf.Item.QualifiedId,
                LocalId = leaf.Item.Id,
                Definition = leaf.Item,
                ItemCopy = leaf,
                Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
                Conditions = leaf.CopyConditionSet(),
                AreaId = area.QualifiedId,
                X = ox,
                Y = oy,
                WorldX = itemWx,
                WorldY = itemWy,
                WorldZ = itemWz,
                CommitConditions = updated =>
                {
                    if (objState.Contents is not null && parsed.Index >= 0 && parsed.Index < objState.Contents.Count)
                    {
                        ItemCopy currentRoot = objState.Contents[parsed.Index];
                        objState.Contents[parsed.Index] = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                    }
                },
                UpdateItemCopy = updater =>
                {
                    if (objState.Contents is null || parsed.Index < 0 || parsed.Index >= objState.Contents.Count)
                    {
                        return false;
                    }

                    ItemCopy currentRoot = objState.Contents[parsed.Index];
                    objState.Contents[parsed.Index] = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, updater);
                    return true;
                },
                TransformInto = targetId =>
                {
                    if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem
                        || objState.Contents is null || parsed.Index < 0 || parsed.Index >= objState.Contents.Count)
                    {
                        return false;
                    }

                    ItemCopy currentRoot = objState.Contents[parsed.Index];
                    objState.Contents[parsed.Index] = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, _ => ItemCopy.Default(nextItem));
                    return true;
                },
            };
            return CoreTargetHelpers.WrapResolved(resolved);
        }

        return null;
    }

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Rules.Find(DefinitionTypes.Area, areaId, out _) is not Definition area)
        {
            yield break;
        }

        // Read every live (non-removed) board object including concealed ones so physical stimuli still
        // reach hidden objects, while tagging Concealed so visibility-sensitive consumers filter them.
        HashSet<string> visibleIds = campaign.Runner.Board.AllInArea(area, includeConcealed: false)
            .Select(o => o.Id)
            .ToHashSet(StringComparer.Ordinal);
        HashSet<string> yieldedIds = new(StringComparer.Ordinal);
        foreach (BoardObject boardObj in campaign.Runner.Board.AllInArea(area, includeConcealed: true))
        {
            if (!yieldedIds.Add(boardObj.Id))
            {
                continue;
            }

            if (Resolve(context, EntityPlace.AreaObject(areaId, boardObj.Id).Key) is WorldTarget target)
            {
                if (!visibleIds.Contains(boardObj.Id) && target.OwnerPayload is ResolvedEntity resolved)
                {
                    yield return CoreTargetHelpers.WrapResolved(resolved, target.Aliases, concealed: true, extents: target.Extents, positionIsCenter: target.PositionIsCenter, surfaceMargin: target.SurfaceMargin);
                }
                else
                {
                    yield return target;
                }
            }
        }
    }

    public IEnumerable<string> EnumerateChildren(DomainContext context, string place)
    {
        if (Resolve(context, place)?.OwnerPayload is not ResolvedEntity resolved)
        {
            yield break;
        }

        if (resolved.Place.Kind == EntityPlaceKind.AreaObject && resolved.ObjectState?.Contents is List<ItemCopy> objItems)
        {
            for (int i = 0; i < objItems.Count; i++)
            {
                yield return EntityPlace.ObjectItem(resolved.Place.AreaId!, resolved.Place.TargetId!, i).Key;
            }
        }
        else if (resolved.ItemCopy is ItemCopy copy && copy.Contents.Count > 0)
        {
            foreach (string child in CoreTargetHelpers.EnumerateNestedItemPlaces(resolved.Place, copy))
            {
                yield return child;
            }
        }
    }

    public string? ParentOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep is not null
            ? StimulusEngine.ParentContainerPlace(ep)?.Key
            : null;

    public string? HolderOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep?.Kind == EntityPlaceKind.ObjectItem
            ? EntityPlace.AreaObject(ep.AreaId!, ep.TargetId!).Key
            : null;

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        CampaignState state = CampaignContext.Of(context).Campaign;
        foreach ((string key, WorldObjectState objState) in state.Features.ObjectStates)
        {
            if (key.StartsWith("actor:", StringComparison.Ordinal))
            {
                continue;
            }

            string effectiveKey = key;
            if (key.StartsWith("dyn:", StringComparison.Ordinal))
            {
                effectiveKey = key[4..];
                if (!state.Features.DynamicObjects.ContainsKey(effectiveKey))
                {
                    continue;
                }
            }
            else if (objState.Removed || state.Features.DynamicObjects.ContainsKey(key))
            {
                continue;
            }

            if (!StimulusEngine.TrySplitObjectKey(effectiveKey, out string areaId, out string objId))
            {
                continue;
            }

            if (objState.ActiveConditions.Count > 0)
            {
                yield return EntityPlace.AreaObject(areaId, objId).Key;
            }

            if (objState.Contents is not null)
            {
                for (int idx = 0; idx < objState.Contents.Count; idx++)
                {
                    int capturedIdx = idx;
                    foreach (string itemPlace in CoreTargetHelpers.EnumerateItemTreeConditionPlaces(
                        objState.Contents[idx],
                        path => EntityPlace.ObjectItem(areaId, objId, capturedIdx, path)))
                    {
                        yield return itemPlace;
                    }
                }
            }
        }
    }
}

/// <summary>Registered by <see cref="FeaturesDomain"/> for <c>floor:&lt;area&gt;@&lt;x&gt;,&lt;y&gt;:&lt;idx&gt;[/...]</c> item copies.</summary>
internal sealed class FloorItemTargetProvider : IWorldTargetProvider
{
    public string Id => "features.floor";

    public IReadOnlyList<string> Prefixes => ["floor"];

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        if (!EntityPlace.TryParse(place, out EntityPlace? parsed) || parsed?.Kind != EntityPlaceKind.FloorItem || parsed.AreaId is null)
        {
            return null;
        }

        CampaignRunner runner = CampaignContext.Of(context).Runner;
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;
        List<int> matchingIndices = [];
        for (int i = 0; i < state.Features.FloorItems.Count; i++)
        {
            FloorItem fi = state.Features.FloorItems[i];
            if (fi.Area.QualifiedId == parsed.AreaId && fi.X == parsed.X && fi.Y == parsed.Y)
            {
                matchingIndices.Add(i);
            }
        }

        if (parsed.Index < 0 || parsed.Index >= matchingIndices.Count)
        {
            return null;
        }

        int globalIndex = matchingIndices[parsed.Index];
        FloorItem stack = state.Features.FloorItems[globalIndex];
        ItemCopy? leaf = StimulusEngine.FollowContainerPath(stack.Copy, parsed.ContainerPath);
        if (leaf is null)
        {
            return null;
        }

        double? floorWx = stack.WorldX;
        double? floorWy = stack.WorldY;
        double? floorWz = stack.WorldZ;
        (double HalfX, double HalfY, double Height)? floorExtents = null;
        if (ContinuousAreaConfig.IsContinuous(stack.Area))
        {
            floorWx ??= stack.X + 0.5;
            floorWy ??= stack.Y + 0.5;
            floorWz ??= runner.World.Ground(new WorldPoint(stack.Area.QualifiedId, floorWx.Value, floorWy.Value));
            floorExtents = (0.35, 0.35, 0.35);
        }

        ResolvedEntity resolved = new()
        {
            Place = parsed,
            Name = leaf.DisplayName,
            Kind = "item",
            DisplayToken = leaf.DisplayName,
            DefinitionId = leaf.Item.QualifiedId,
            LocalId = leaf.Item.Id,
            Definition = leaf.Item,
            ItemCopy = leaf,
            Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
            Conditions = leaf.CopyConditionSet(),
            AreaId = parsed.AreaId,
            X = parsed.X,
            Y = parsed.Y,
            WorldX = floorWx,
            WorldY = floorWy,
            WorldZ = floorWz,
            CommitConditions = updated =>
            {
                StimulusEngine.WriteFloorCopy(state, parsed, leafCopy => leafCopy.WithConditions(updated));
            },
            UpdateItemCopy = updater => StimulusEngine.WriteFloorCopy(state, parsed, updater),
            TransformInto = targetId =>
            {
                if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem)
                {
                    return false;
                }

                return StimulusEngine.WriteFloorCopy(state, parsed, _ => ItemCopy.Default(nextItem));
            },
        };
        return CoreTargetHelpers.WrapResolved(resolved, extents: floorExtents);
    }

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
    {
        CampaignState state = CampaignContext.Of(context).Campaign;
        Dictionary<(int X, int Y), int> cellCounts = [];
        foreach (FloorItem stack in state.Features.FloorItems)
        {
            if (!string.Equals(stack.Area.QualifiedId, areaId, StringComparison.Ordinal))
            {
                continue;
            }

            (int, int) key = (stack.X, stack.Y);
            int idx = cellCounts.GetValueOrDefault(key);
            cellCounts[key] = idx + 1;
            if (Resolve(context, EntityPlace.FloorItem(areaId, stack.X, stack.Y, idx).Key) is WorldTarget target)
            {
                yield return target;
            }
        }
    }

    public IEnumerable<string> EnumerateChildren(DomainContext context, string place)
    {
        if (Resolve(context, place)?.OwnerPayload is ResolvedEntity { ItemCopy: ItemCopy copy, Place: EntityPlace ep } && copy.Contents.Count > 0)
        {
            return CoreTargetHelpers.EnumerateNestedItemPlaces(ep, copy);
        }

        return [];
    }

    public string? ParentOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep is not null
            ? StimulusEngine.ParentContainerPlace(ep)?.Key
            : null;

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        CampaignState state = CampaignContext.Of(context).Campaign;
        Dictionary<(string AreaId, int X, int Y), int> floorCounters = [];
        foreach (FloorItem stack in state.Features.FloorItems)
        {
            (string, int, int) cellKey = (stack.Area.QualifiedId, stack.X, stack.Y);
            int idx = floorCounters.GetValueOrDefault(cellKey);
            floorCounters[cellKey] = idx + 1;
            int capturedIdx = idx;
            foreach (string key in CoreTargetHelpers.EnumerateItemTreeConditionPlaces(
                stack.Copy,
                path => EntityPlace.FloorItem(stack.Area.QualifiedId, stack.X, stack.Y, capturedIdx, path)))
            {
                yield return key;
            }
        }
    }
}

/// <summary>Registered by <see cref="ActorsDomain"/> for <c>actor:&lt;area&gt;@&lt;id&gt;</c> and <c>actoritem:&lt;area&gt;@&lt;id&gt;:&lt;idx&gt;[/...]</c>.</summary>
internal sealed class AreaActorTargetProvider : IWorldTargetProvider
{
    public string Id => "actors.world";

    public IReadOnlyList<string> Prefixes => ["actor", "actoritem"];

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        if (!EntityPlace.TryParse(place, out EntityPlace? parsed) || parsed is null || parsed.AreaId is null || parsed.TargetId is null)
        {
            return null;
        }

        CampaignRunner runner = CampaignContext.Of(context).Runner;
        CampaignState state = runner.State;
        RuleSet rules = runner.Rules;
        if (rules.Find(DefinitionTypes.Area, parsed.AreaId, out _) is not Definition area)
        {
            return null;
        }

        if (parsed.Kind == EntityPlaceKind.AreaActor)
        {
            ActiveActor? liveActor = runner.Actors.InArea(area)
                .FirstOrDefault(a => string.Equals(a.Id, parsed.TargetId, StringComparison.OrdinalIgnoreCase));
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
            else if (StimulusEngine.TryFindAreaActor(area, parsed.TargetId, out JsonElement actorJson))
            {
                resolvedId = actorJson.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString()! : parsed.TargetId;
                name = actorJson.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString()! : resolvedId;
                ax = actorJson.TryGetProperty("at", out JsonElement atEl) && atEl.GetArrayLength() >= 2 ? atEl[0].GetInt32() : 0;
                ay = actorJson.TryGetProperty("at", out JsonElement atEl2) && atEl2.GetArrayLength() >= 2 ? atEl2[1].GetInt32() : 0;
                tags = new HashSet<string>(runner.Actors.TagsOf(area, resolvedId), StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                return null;
            }

            string key = StimulusEngine.ObjectKey(area.QualifiedId, resolvedId);
            ConditionSet conds = state.Features.ActorConditions.TryGetValue(key, out ConditionSet? existingConds)
                ? existingConds
                : new ConditionSet();

            double? actorWx = null;
            double? actorWy = null;
            double? actorWz = null;
            (double HalfX, double HalfY, double Height)? actorExtents = null;
            if (ContinuousAreaConfig.IsContinuous(area))
            {
                (double rx, double ry, double rz) = CoreTargetHelpers.ResolveActorWorldPose(runner, area, resolvedId, ax, ay);
                actorWx = rx;
                actorWy = ry;
                actorWz = rz;
                ax = (int)Math.Floor(rx);
                ay = (int)Math.Floor(ry);
                actorExtents = (0.45, 0.45, 1.8);
            }

            ResolvedEntity resolved = new()
            {
                Place = parsed,
                Name = name,
                Kind = "actor",
                DisplayToken = resolvedId,
                DefinitionId = key,
                LocalId = resolvedId,
                Tags = tags,
                Conditions = conds,
                AreaId = area.QualifiedId,
                X = ax,
                Y = ay,
                WorldX = actorWx,
                WorldY = actorWy,
                WorldZ = actorWz,
                CommitConditions = updated =>
                {
                    if (updated.Count > 0)
                    {
                        state.Features.ActorConditions[key] = updated;
                    }
                    else
                    {
                        state.Features.ActorConditions.Remove(key);
                    }
                },
            };
            return CoreTargetHelpers.WrapResolved(resolved, extents: actorExtents);
        }

        if (parsed.Kind == EntityPlaceKind.ActorItem)
        {
            string actorOwner = runner.AreaObjects.OwnerOfActor(area, parsed.TargetId);
            string effectiveOwner = string.Equals(actorOwner, "none", StringComparison.OrdinalIgnoreCase)
                ? $"actor:{parsed.TargetId}"
                : actorOwner;
            bool readOnly = context.DiceOrNull is null;
            List<ItemCopy>? contents = readOnly
                ? WorldSpellOperations.PeekActorContainer(runner, area, parsed.TargetId, effectiveOwner)
                : WorldSpellOperations.GetOrInitActorContainer(runner, area, parsed.TargetId, effectiveOwner);
            if (contents is null || parsed.Index < 0 || parsed.Index >= contents.Count)
            {
                return null;
            }

            ItemCopy root = contents[parsed.Index];
            ItemCopy? leaf = StimulusEngine.FollowContainerPath(root, parsed.ContainerPath);
            if (leaf is null)
            {
                return null;
            }

            ActiveActor? liveActor = runner.Actors.InArea(area)
                .FirstOrDefault(a => string.Equals(a.Id, parsed.TargetId, StringComparison.OrdinalIgnoreCase));
            int? ax = liveActor?.X;
            int? ay = liveActor?.Y;
            if (ax is null && StimulusEngine.TryFindAreaActor(area, parsed.TargetId, out JsonElement actorJson)
                && actorJson.TryGetProperty("at", out JsonElement atEl) && atEl.GetArrayLength() >= 2)
            {
                ax = atEl[0].GetInt32();
                ay = atEl[1].GetInt32();
            }

            double? itemWx = null;
            double? itemWy = null;
            double? itemWz = null;
            if (ContinuousAreaConfig.IsContinuous(area) && ax is int iax && ay is int iay)
            {
                (double awx, double awy, double awz) = CoreTargetHelpers.ResolveActorWorldPose(runner, area, parsed.TargetId, iax, iay);
                itemWx = awx;
                itemWy = awy;
                itemWz = awz;
                ax = (int)Math.Floor(awx);
                ay = (int)Math.Floor(awy);
            }

            ResolvedEntity resolved = new()
            {
                Place = parsed,
                Name = leaf.DisplayName,
                Kind = "item",
                DisplayToken = leaf.DisplayName,
                DefinitionId = leaf.Item.QualifiedId,
                LocalId = leaf.Item.Id,
                Definition = leaf.Item,
                ItemCopy = leaf,
                Tags = SystemicDefinitions.ReadTags(leaf.Item.Json),
                Conditions = leaf.CopyConditionSet(),
                AreaId = area.QualifiedId,
                X = ax,
                Y = ay,
                WorldX = itemWx,
                WorldY = itemWy,
                WorldZ = itemWz,
                CommitConditions = updated =>
                {
                    if (parsed.Index < contents.Count)
                    {
                        ItemCopy currentRoot = contents[parsed.Index];
                        contents[parsed.Index] = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, leafCopy => leafCopy.WithConditions(updated));
                    }
                },
                UpdateItemCopy = updater =>
                {
                    if (parsed.Index >= contents.Count)
                    {
                        return false;
                    }

                    ItemCopy currentRoot = contents[parsed.Index];
                    contents[parsed.Index] = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, updater);
                    return true;
                },
                TransformInto = targetId =>
                {
                    if (rules.Find(DefinitionTypes.Item, targetId, out _) is not Definition nextItem || parsed.Index >= contents.Count)
                    {
                        return false;
                    }

                    ItemCopy currentRoot = contents[parsed.Index];
                    contents[parsed.Index] = StimulusEngine.ReplaceAtContainerPath(currentRoot, parsed.ContainerPath, _ => ItemCopy.Default(nextItem));
                    return true;
                },
            };
            return CoreTargetHelpers.WrapResolved(resolved);
        }

        return null;
    }

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Rules.Find(DefinitionTypes.Area, areaId, out _) is not Definition area)
        {
            yield break;
        }

        // Uses live runner.Actors.InArea(area) positions (moved & visiting actors included).
        foreach (ActiveActor actor in campaign.Runner.Actors.InArea(area))
        {
            if (Resolve(context, EntityPlace.AreaActor(areaId, actor.Id).Key) is WorldTarget target)
            {
                yield return target;
            }
        }
    }

    public IEnumerable<string> EnumerateChildren(DomainContext context, string place)
    {
        if (Resolve(context, place)?.OwnerPayload is not ResolvedEntity resolved)
        {
            yield break;
        }

        if (resolved.Place.Kind == EntityPlaceKind.AreaActor
            && resolved.Place.AreaId is string areaId
            && resolved.Place.TargetId is string actorId)
        {
            CampaignRunner runner = CampaignContext.Of(context).Runner;
            if (runner.Rules.Find(DefinitionTypes.Area, areaId, out _) is Definition area)
            {
                string actorOwner = runner.AreaObjects.OwnerOfActor(area, actorId);
                string effectiveOwner = string.Equals(actorOwner, "none", StringComparison.OrdinalIgnoreCase)
                    ? $"actor:{actorId}"
                    : actorOwner;
                bool readOnly = context.DiceOrNull is null;
                List<ItemCopy>? items = readOnly
                    ? WorldSpellOperations.PeekActorContainer(runner, area, actorId, effectiveOwner)
                    : WorldSpellOperations.GetOrInitActorContainer(runner, area, actorId, effectiveOwner);
                if (items is not null)
                {
                    for (int i = 0; i < items.Count; i++)
                    {
                        yield return EntityPlace.ActorItem(areaId, actorId, i).Key;
                    }
                }
            }
        }
        else if (resolved.ItemCopy is ItemCopy copy && copy.Contents.Count > 0)
        {
            foreach (string child in CoreTargetHelpers.EnumerateNestedItemPlaces(resolved.Place, copy))
            {
                yield return child;
            }
        }
    }

    public string? ParentOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep is not null
            ? StimulusEngine.ParentContainerPlace(ep)?.Key
            : null;

    public string? HolderOf(DomainContext context, string place) =>
        EntityPlace.TryParse(place, out EntityPlace? ep) && ep?.Kind == EntityPlaceKind.ActorItem
            ? EntityPlace.AreaActor(ep.AreaId!, ep.TargetId!).Key
            : null;

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        CampaignState state = CampaignContext.Of(context).Campaign;
        foreach ((string key, ConditionSet conds) in state.Features.ActorConditions)
        {
            if (conds.Count > 0
                && !key.StartsWith("body:", StringComparison.Ordinal)
                && StimulusEngine.TrySplitObjectKey(key, out string areaId, out string actorId))
            {
                yield return EntityPlace.AreaActor(areaId, actorId).Key;
            }
        }

        foreach ((string key, WorldObjectState objState) in state.Features.ObjectStates)
        {
            if (objState.Removed || !key.StartsWith("actor:", StringComparison.Ordinal) || objState.Contents is null)
            {
                continue;
            }

            if (StimulusEngine.TrySplitObjectKey(key[6..], out string actorAreaId, out string actorId))
            {
                for (int idx = 0; idx < objState.Contents.Count; idx++)
                {
                    int capturedIdx = idx;
                    foreach (string itemPlace in CoreTargetHelpers.EnumerateItemTreeConditionPlaces(
                        objState.Contents[idx],
                        path => EntityPlace.ActorItem(actorAreaId, actorId, capturedIdx, path)))
                    {
                        yield return itemPlace;
                    }
                }
            }
        }
    }
}

/// <summary>Registered by <see cref="GridWorldDomain"/> for <c>tile:&lt;area&gt;@&lt;x&gt;,&lt;y&gt;</c> map cells.</summary>
internal sealed class TileTargetProvider : IWorldTargetProvider
{
    public string Id => "grid.tiles";

    public IReadOnlyList<string> Prefixes => ["tile"];

    public WorldTarget? Resolve(DomainContext context, string place)
    {
        if (!EntityPlace.TryParse(place, out EntityPlace? parsed) || parsed?.Kind != EntityPlaceKind.Tile || parsed.AreaId is null)
        {
            return null;
        }

        CampaignContext campaign = CampaignContext.Of(context);
        RuleSet rules = campaign.Rules;
        CampaignState state = campaign.Campaign;
        if (rules.Find(DefinitionTypes.Area, parsed.AreaId, out _) is not Definition area)
        {
            return null;
        }

        (string tileName, HashSet<string> tileTags, bool inBounds) = StimulusEngine.ReadTileInfo(rules, area, parsed.X, parsed.Y);
        if (!inBounds)
        {
            return null;
        }

        string key = StimulusEngine.TileKey(area.QualifiedId, parsed.X, parsed.Y);
        ConditionSet conds = state.Features.TileConditions.TryGetValue(key, out ConditionSet? existingConds)
            ? existingConds
            : new ConditionSet();

        ResolvedEntity resolved = new()
        {
            Place = parsed,
            Name = $"{tileName} [{parsed.X}, {parsed.Y}]",
            Kind = "tile",
            DisplayToken = $"tile:{parsed.X},{parsed.Y}",
            DefinitionId = key,
            LocalId = $"{parsed.X},{parsed.Y}",
            Tags = tileTags,
            Conditions = conds,
            AreaId = area.QualifiedId,
            X = parsed.X,
            Y = parsed.Y,
            CommitConditions = updated =>
            {
                if (updated.Count > 0)
                {
                    state.Features.TileConditions[key] = updated;
                }
                else
                {
                    state.Features.TileConditions.Remove(key);
                }
            },
        };
        return CoreTargetHelpers.WrapResolved(resolved);
    }

    public IEnumerable<WorldTarget> EnumerateSpatial(DomainContext context, string areaId) => [];

    public IEnumerable<string> EnumerateAllPlaces(DomainContext context)
    {
        CampaignState state = CampaignContext.Of(context).Campaign;
        foreach ((string key, ConditionSet conds) in state.Features.TileConditions)
        {
            if (conds.Count > 0 && StimulusEngine.TrySplitTileKey(key, out string areaId, out int x, out int y))
            {
                yield return EntityPlace.Tile(areaId, x, y).Key;
            }
        }
    }
}
