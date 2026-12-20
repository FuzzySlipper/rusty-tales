using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Projected state of one weighted pressure plate in an area.</summary>
public sealed record WeightedPlateInfo(int TriggerIndex, int X, int Y, bool Pressed, string? Id);

/// <summary>Projected state of one currently open vertical pit cell in an area.</summary>
public sealed record ActivePitInfo(int CellIndex, int X, int Y, Definition TargetArea, int DestX, int DestY);

/// <summary>Floor puzzles: items resting on floors (drop, take, throw), weighted pressure plates, trigger-opened and -closed cells, and pits.</summary>
public sealed class Puzzles(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    private const int MaxThrowDistance = 3;

    /// <summary>Seeds initial <c>area.floor_items</c> stacks across all areas into a fresh <see cref="CampaignState"/>.</summary>
    internal static void SeedFloorItems(RuleSet rules, CampaignState state)
    {
        foreach (Definition area in rules.OfType(DefinitionTypes.Area))
        {
            SeedFloorItems(rules, state, area);
        }
    }

    /// <summary>Seeds one area's initial <c>floor_items</c>, as a fresh campaign does and as a newly generated area needs.</summary>
    internal static void SeedFloorItems(RuleSet rules, CampaignState state, Definition area)
    {
        if (!area.Json.TryGetProperty("floor_items", out JsonElement floorItems))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement stack in floorItems.EnumerateArray())
        {
            JsonElement at = stack.GetProperty("at");
            int x = at[0].GetInt32();
            int y = at[1].GetInt32();
            Definition item = rules.Reference(area, $"$.floor_items[{index}].item");
            int count = stack.TryGetProperty("count", out JsonElement countEl) ? Math.Max(1, countEl.GetInt32()) : 1;
            bool identified = !stack.TryGetProperty("identified", out JsonElement idEl) || idEl.GetBoolean();
            AddFloorItemToState(state, area, x, y, ItemCopy.Default(item, identified), count);
            index++;
        }
    }

    private static bool SameItemState(ItemCopy a, ItemCopy b)
    {
        if (a.State.Count != b.State.Count)
        {
            return false;
        }

        foreach ((string k, Value v) in a.State)
        {
            if (!b.State.TryGetValue(k, out Value other) || !Equals(v, other))
            {
                return false;
            }
        }

        return true;
    }

    private static void AddFloorItemToState(
        CampaignState state,
        Definition area,
        int x,
        int y,
        ItemCopy copy,
        int count = 1,
        double? worldX = null,
        double? worldY = null,
        double? worldZ = null)
    {
        if (count <= 0)
        {
            return;
        }

        FloorItem? existing = worldX is null && copy.Conditions.Count == 0 && copy.Contents.Count == 0
            ? state.FloorItems.FirstOrDefault(s =>
                s.Area == area
                && s.WorldX is null
                && s.X == x
                && s.Y == y
                && s.Copy.Item == copy.Item
                && s.Copy.Identified == copy.Identified
                && s.Copy.Cursed == copy.Cursed
                && s.Copy.Charges == copy.Charges
                && string.Equals(s.Copy.Owner, copy.Owner, StringComparison.Ordinal)
                && (s.Copy.InscribedSpells is null ? copy.InscribedSpells is null : copy.InscribedSpells is not null && s.Copy.InscribedSpells.SequenceEqual(copy.InscribedSpells))
                && s.Copy.Conditions.Count == 0
                && s.Copy.Contents.Count == 0
                && SameItemState(s.Copy, copy))
            : null;
        if (existing is not null)
        {
            existing.Count += count;
            state.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
            return;
        }

        state.FloorItems.Add(new FloorItem
        {
            Area = area,
            X = x,
            Y = y,
            WorldX = worldX,
            WorldY = worldY,
            WorldZ = worldZ,
            Copy = copy,
            Count = count,
        });
        state.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
    }

    /// <summary>Returns all persistent floor item stacks resting at <c>(x, y)</c> in <paramref name="area"/>.</summary>
    public IReadOnlyList<FloorItem> FloorItemsAt(Definition area, int x, int y)
    {
        return State.FloorItems.Where(s => s.Area == area && s.X == x && s.Y == y && s.Count > 0).ToList();
    }

    /// <summary>Returns all persistent floor item stacks resting in <paramref name="area"/> (or the current area).</summary>
    public IReadOnlyList<FloorItem> FloorItemsInArea(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        return State.FloorItems.Where(s => s.Area == targetArea && s.Count > 0).ToList();
    }

    private void RemoveFloorItem(FloorItem stack, int count = 1)
    {
        stack.Count -= count;
        if (stack.Count <= 0)
        {
            State.FloorItems.Remove(stack);
        }

        State.Domains.Find(Systemic.SystemicDomain.Section)?.ClockIndex.MarkDirty();
    }

    private bool TryTakePackCopy(int? member, string itemOrPlace, string verb, List<PlayFact> facts, out Character actor, out Pack sourcePack, out int cellIndex, out ItemCopy copy)
    {
        actor = null!;
        sourcePack = null!;
        cellIndex = -1;
        copy = null!;

        if (member is int memberIdx)
        {
            if (!runner.Equipment.TryPartyMember(memberIdx, verb, out Character chosen, facts))
            {
                return false;
            }

            actor = chosen;
            return TryLocateItemInPack(chosen, itemOrPlace, verb, facts, out sourcePack, out cellIndex, out copy);
        }

        if (State.Party.Count == 0)
        {
            facts.Add(new RefusedFact("There is no party member here."));
            return false;
        }

        if (runner.Packs.Shared)
        {
            actor = State.Party[0];
            return TryLocateItemInPack(actor, itemOrPlace, verb, facts, out sourcePack, out cellIndex, out copy);
        }

        foreach (Character candidate in State.Party)
        {
            List<PlayFact> probeFacts = [];
            if (TryLocateItemInPack(candidate, itemOrPlace, verb, probeFacts, out sourcePack, out cellIndex, out copy))
            {
                actor = candidate;
                return true;
            }
        }

        facts.Add(new RefusedFact($"No party member carries '{itemOrPlace}' in their pack."));
        return false;
    }

    private bool TryLocateItemInPack(Character character, string itemOrPlace, string verb, List<PlayFact> facts, out Pack pack, out int cellIndex, out ItemCopy copy)
    {
        pack = runner.Packs.PackOf(State, character);
        cellIndex = -1;
        copy = null!;

        if (Rules.Find(DefinitionTypes.Item, itemOrPlace, out _) is Definition item)
        {
            cellIndex = pack.IndexOf(item);
            if (cellIndex < 0)
            {
                facts.Add(new RefusedFact($"{item.Name} is not in {runner.Equipment.PackLabel(character)}. {runner.Equipment.CarriedGuidance(character, verb)}"));
                return false;
            }

            copy = pack.CopyAt(cellIndex)!;
            return true;
        }

        for (int i = 0; i < pack.Cells.Count; i++)
        {
            if (pack.CopyAt(i) is ItemCopy candidate
                && (string.Equals(candidate.Item.Id, itemOrPlace, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candidate.DisplayName, itemOrPlace, StringComparison.OrdinalIgnoreCase)
                    || candidate.DisplayName.Contains(itemOrPlace, StringComparison.OrdinalIgnoreCase)))
            {
                cellIndex = i;
                copy = candidate;
                return true;
            }
        }

        if (runner.Equipment.TryResolvePackSource(character, itemOrPlace, verb, facts, out Equipment.CellPlace? resolvedSource, out ItemCopy? resolvedCopy)
            && resolvedSource?.Cell is int resolvedCell
            && resolvedCopy is not null)
        {
            pack = resolvedSource.Pack;
            cellIndex = resolvedCell;
            copy = resolvedCopy;
            return true;
        }

        if (facts.Count == 0)
        {
            facts.Add(new RefusedFact($"'{itemOrPlace}' is not in {runner.Equipment.PackLabel(character)}. {runner.Equipment.CarriedGuidance(character, verb)}"));
        }

        return false;
    }

    /// <summary>
    /// Computes a collision-clamped landing point in front of the party in a continuous 3D area
    /// so dropped/tossed items land visibly in front of the player without clipping into walls (#11876).
    /// </summary>
    internal (int CellX, int CellY, double WorldX, double WorldY, double WorldZ) ComputeContinuousDropPoint(Definition area)
    {
        ContinuousAreaConfig config = runner.Continuous.ConfigOf(area);
        WorldPose pose = ContinuousWorldDomain.ActivePose(State)
            ?? new WorldPose(new WorldPoint(area.QualifiedId, State.X + 0.5, State.Y + 0.5, runner.Grid.GroundAt(area, State.X + 0.5, State.Y + 0.5)), (int)State.Facing * 90.0, 0.0);

        double yawRad = pose.Yaw * (Math.PI / 180.0);
        double fwdX = Math.Sin(yawRad);
        double fwdY = -Math.Cos(yawRad);
        double desiredDist = Math.Clamp(config.BodyRadius + 0.9, 0.75, 1.65);
        double castZ = pose.Point.Z + Math.Max(0.35, config.EyeHeight * 0.65);
        double landDist = desiredDist;

        if (runner.SpatialBackend is not null)
        {
            ISpatialSession session = runner.Continuous.SyncPlaceCollision(area, out _);
            SpatialVec3 fromEng = new(pose.Point.X, castZ, pose.Point.Y);
            SpatialVec3 toEng = new(pose.Point.X + (fwdX * desiredDist), castZ, pose.Point.Y + (fwdY * desiredDist));
            SpatialSegmentHit hit = session.CastSegment(fromEng, toEng);
            if (hit.Hit)
            {
                double hitDist = Math.Clamp(hit.Distance, 0.0, desiredDist);
                landDist = Math.Max(0.18, hitDist - 0.22);
            }
        }

        double landX = Math.Clamp(pose.Point.X + (fwdX * landDist), config.BoundsMin.X + 0.1, config.BoundsMax.X - 0.1);
        double landY = Math.Clamp(pose.Point.Y + (fwdY * landDist), config.BoundsMin.Y + 0.1, config.BoundsMax.Y - 0.1);
        double landZ = runner.Grid.GroundAt(area, landX, landY);
        AreaMap? map = area.Json.TryGetProperty("map", out _) ? runner.Grid.Map(area) : null;
        int cx = map is not null ? Math.Clamp((int)Math.Floor(landX), 0, map.Width - 1) : (int)Math.Floor(landX);
        int cy = map is not null ? Math.Clamp((int)Math.Floor(landY), 0, map.Height - 1) : (int)Math.Floor(landY);
        return (cx, cy, Math.Round(landX, 4), Math.Round(landY, 4), Math.Round(landZ, 4));
    }

    /// <summary>Places <paramref name="copy"/> on floor cell (<paramref name="x"/>, <paramref name="y"/>) and invalidates the systemic condition clock index.</summary>
    internal void DropCopyAtCell(Definition area, int x, int y, ItemCopy copy) =>
        AddFloorItemToState(State, area, x, y, copy);

    /// <summary>Drops <paramref name="copy"/> into the current area (tossing forward with wall/floor clamping in continuous 3D areas).</summary>
    internal FloorItem DropCopyIntoWorld(ItemCopy copy, string actorName, List<PlayFact> facts)
    {
        if (ContinuousAreaConfig.IsContinuous(State.Area))
        {
            (int cx, int cy, double wx, double wy, double wz) = ComputeContinuousDropPoint(State.Area);
            AddFloorItemToState(State, State.Area, cx, cy, copy, 1, wx, wy, wz);
            facts.Add(new TextFact($"{actorName} tosses {copy.DisplayName} onto the ground."));
            return State.FloorItems[^1];
        }

        AddFloorItemToState(State, State.Area, State.X, State.Y, copy);
        facts.Add(new TextFact($"{actorName} drops {copy.DisplayName} onto the floor."));
        return State.FloorItems[^1];
    }

    internal void DropItem(int? member, string itemOrPlace, DiceRoller dice, List<PlayFact> facts)
    {
        if (Conditions.EntityPlace.TryParse(itemOrPlace, out Conditions.EntityPlace? exactPlace)
            && exactPlace is { Kind: Conditions.EntityPlaceKind.WornItem or Conditions.EntityPlaceKind.PackItem })
        {
            if (Conditions.ItemPlaceResolver.TryResolve(runner, exactPlace) is not Conditions.ResolvedItemPlace resolved)
            {
                facts.Add(new RefusedFact($"No carried item copy was found at place '{itemOrPlace}'."));
                return;
            }

            if (exactPlace.Kind == Conditions.EntityPlaceKind.WornItem
                && exactPlace.ContainerPath.Count == 0
                && resolved.Copy.Cursed)
            {
                facts.Add(new RefusedFact($"{resolved.Copy.DisplayName} is cursed and cannot be dropped."));
                return;
            }

            string who = resolved.DisplayMember
                ?? (member is int m && m >= 1 && m <= State.Party.Count
                    ? State.Party[m - 1].Name
                    : (State.Party.Count > 0 ? State.Party[0].Name : "The party"));
            ItemCopy exactCopy = resolved.Copy;
            resolved.Take();
            DropCopyIntoWorld(exactCopy, who, facts);
            SyncWeightedTriggers(State.Area, dice, facts);
            return;
        }

        if (!TryTakePackCopy(member, itemOrPlace, "drop", facts, out Character actor, out Pack pack, out int cellIndex, out ItemCopy copy))
        {
            return;
        }

        pack.RemoveAt(cellIndex);
        DropCopyIntoWorld(copy, actor.Name, facts);
        SyncWeightedTriggers(State.Area, dice, facts);
    }

    /// <summary>Picks up one copy from a specific <see cref="FloorItem"/> stack (used by continuous 3D <see cref="WorldInteraction"/>, #11876).</summary>
    internal bool TakeSpecificFloorItem(FloorItem chosen, DiceRoller dice, List<PlayFact> facts)
    {
        if (chosen.Count <= 0 || !State.FloorItems.Contains(chosen))
        {
            facts.Add(new RefusedFact("that item is no longer there."));
            return false;
        }

        Character? recipient;
        Pack targetPack;
        if (runner.Packs.Shared)
        {
            if (State.Inventory.FreeCell(runner.Packs.Spaces) < 0)
            {
                facts.Add(new RefusedFact("the party pack is full."));
                return false;
            }

            targetPack = State.Inventory;
            recipient = State.Party.Count > 0 ? State.Party[0] : null;
        }
        else
        {
            recipient = State.Party.FirstOrDefault(c => c.Pack.FreeCell(runner.Packs.Spaces) >= 0);
            if (recipient is null)
            {
                facts.Add(new RefusedFact("every party member's pack is full."));
                return false;
            }

            targetPack = recipient.Pack;
        }

        ItemCopy pickedCopy = chosen.Copy;
        if (runner.Packs.WeightRefusal(runner, recipient, pickedCopy.TotalWeight) is string overweight)
        {
            facts.Add(new RefusedFact(overweight));
            return false;
        }

        RemoveFloorItem(chosen, 1);
        targetPack.Add(pickedCopy);
        string who = runner.Packs.Shared ? (recipient?.Name ?? "The party") : recipient!.Name;
        facts.Add(new TextFact($"{who} picks up {pickedCopy.DisplayName}."));
        SyncWeightedTriggers(State.Area, dice, facts);
        return true;
    }

    internal void TakeItem(int? member, string? itemToken, DiceRoller dice, List<PlayFact> facts)
    {
        if (!string.IsNullOrWhiteSpace(itemToken)
            && Conditions.EntityPlace.TryParse(itemToken, out Conditions.EntityPlace? exactPlace)
            && exactPlace is { Kind: Conditions.EntityPlaceKind.FloorItem or Conditions.EntityPlaceKind.DroppedPickup or Conditions.EntityPlaceKind.CorpseItem })
        {
            TakeByExactPlace(member, exactPlace, dice, facts);
            return;
        }

        IReadOnlyList<FloorItem> here = FloorItemsAt(State.Area, State.X, State.Y);
        if (here.Count == 0)
        {
            facts.Add(new RefusedFact("there is nothing on the floor here."));
            return;
        }

        FloorItem? chosen;
        if (string.IsNullOrWhiteSpace(itemToken))
        {
            chosen = here[0];
        }
        else
        {
            Definition? byDef = Rules.Find(DefinitionTypes.Item, itemToken, out _);
            chosen = here.FirstOrDefault(s =>
                (byDef is not null && s.Copy.Item == byDef)
                || string.Equals(s.Copy.Item.Id, itemToken, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Copy.DisplayName, itemToken, StringComparison.OrdinalIgnoreCase))
                ?? here.FirstOrDefault(s => s.Copy.DisplayName.Contains(itemToken, StringComparison.OrdinalIgnoreCase));
            if (chosen is null)
            {
                string listed = string.Join(", ", here.Select(s => s.Count > 1 ? $"{s.Copy.DisplayName} ({s.Count})" : s.Copy.DisplayName));
                facts.Add(new RefusedFact($"there is no '{itemToken}' on the floor here (on the floor: {listed})."));
                return;
            }
        }

        Character? recipient = null;
        Pack targetPack;
        if (runner.Packs.Shared)
        {
            if (State.Inventory.FreeCell(runner.Packs.Spaces) < 0)
            {
                facts.Add(new RefusedFact("the party pack is full."));
                return;
            }

            targetPack = State.Inventory;
            recipient = member is int m && m >= 1 && m <= State.Party.Count ? State.Party[m - 1] : (State.Party.Count > 0 ? State.Party[0] : null);
        }
        else if (member is int explicitMember)
        {
            if (!runner.Equipment.TryPartyMember(explicitMember, "take", out Character chosenMember, facts))
            {
                return;
            }

            if (chosenMember.Pack.FreeCell(runner.Packs.Spaces) < 0)
            {
                facts.Add(new RefusedFact($"{chosenMember.Name}'s pack is full."));
                return;
            }

            recipient = chosenMember;
            targetPack = chosenMember.Pack;
        }
        else
        {
            recipient = State.Party.FirstOrDefault(c => c.Pack.FreeCell(runner.Packs.Spaces) >= 0);
            if (recipient is null)
            {
                facts.Add(new RefusedFact("every party member's pack is full."));
                return;
            }

            targetPack = recipient.Pack;
        }

        ItemCopy pickedCopy = chosen.Copy;
        if (runner.Packs.WeightRefusal(runner, recipient, pickedCopy.TotalWeight) is string overweight)
        {
            facts.Add(new RefusedFact(overweight));
            return;
        }

        RemoveFloorItem(chosen, 1);
        targetPack.Add(pickedCopy);
        string who = runner.Packs.Shared ? (recipient?.Name ?? "The party") : recipient!.Name;
        facts.Add(new TextFact($"{who} picks up {pickedCopy.DisplayName}."));
        SyncWeightedTriggers(State.Area, dice, facts);
    }

    private void TakeByExactPlace(int? member, Conditions.EntityPlace place, DiceRoller dice, List<PlayFact> facts)
    {
        if (!string.Equals(place.AreaId, State.Area.QualifiedId, StringComparison.Ordinal))
        {
            facts.Add(new RefusedFact($"'{place.Key}' is not in this area."));
            return;
        }

        if (Conditions.ItemPlaceResolver.TryResolve(runner, place) is not Conditions.ResolvedItemPlace resolved)
        {
            facts.Add(new RefusedFact($"No item copy was found at place '{place.Key}'."));
            return;
        }

        // Enforce spatial reach & 3D sight for world places (continuous 3D reach + LOS or grid cell/corpse reach).
        bool continuous = ContinuousAreaConfig.IsContinuous(State.Area);
        ContinuousAreaConfig? contConfig = continuous ? ContinuousAreaConfig.Read(State.Area) : null;
        ContinuousPoseState? contPose = continuous ? ContinuousWorldDomain.Find(State.Domains) : null;
        SpatialVec3? contEye = contPose is not null && contConfig is not null
            ? new SpatialVec3(contPose.X, contPose.Y, contPose.Z + contConfig.EyeHeight)
            : null;
        CampaignContext resolveCtx = new(runner, null, []);

        if (place.Kind == Conditions.EntityPlaceKind.FloorItem)
        {
            if (continuous && contEye is SpatialVec3 eye && contConfig is not null)
            {
                ContinuousReticleConfig reticle = contConfig.Reticle ?? ContinuousReticleConfig.Default;
                string rootKey = Conditions.EntityPlace.FloorItem(place.AreaId!, place.X, place.Y, place.Index).Key;
                WorldTarget? wt = Rules.Domains.ResolveTarget(resolveCtx, rootKey);
                if (wt is null)
                {
                    facts.Add(new RefusedFact($"No item copy was found at place '{place.Key}'."));
                    return;
                }

                if (ContinuousSpatialTargeting.DistanceToTarget(eye, wt) > reticle.Reach + 0.5)
                {
                    facts.Add(new RefusedFact($"{resolved.Copy.DisplayName} is out of reach."));
                    return;
                }

                if (!ContinuousSpatialTargeting.HasSight(runner, State.Area, eye, wt))
                {
                    facts.Add(new RefusedFact($"{resolved.Copy.DisplayName} is blocked from view."));
                    return;
                }
            }
            else if (place.X != State.X || place.Y != State.Y)
            {
                facts.Add(new RefusedFact($"{resolved.Copy.DisplayName} is not on the floor here."));
                return;
            }
        }
        else if (place.Kind == Conditions.EntityPlaceKind.DroppedPickup
            && WorldInteractionDomain.Find(State.Domains) is WorldInteractionState wiState)
        {
            DroppedPickup? pickup = wiState.DroppedPickups.FirstOrDefault(p =>
                string.Equals(p.AreaId, place.AreaId, StringComparison.Ordinal)
                && string.Equals(p.Id, place.TargetId, StringComparison.Ordinal));
            if (pickup is null)
            {
                facts.Add(new RefusedFact($"No item copy was found at place '{place.Key}'."));
                return;
            }

            if (continuous && contEye is SpatialVec3 eye && contConfig is not null)
            {
                ContinuousReticleConfig reticle = contConfig.Reticle ?? ContinuousReticleConfig.Default;
                string rootKey = WorldInteractionTargetProvider.PickupPlace(place.AreaId!, place.TargetId!);
                WorldTarget? wt = Rules.Domains.ResolveTarget(resolveCtx, rootKey);
                double maxReach = Math.Max(reticle.Reach, pickup.CollectRadius) + 0.5;
                if (wt is not null)
                {
                    if (ContinuousSpatialTargeting.DistanceToTarget(eye, wt) > maxReach)
                    {
                        facts.Add(new RefusedFact($"{resolved.Copy.DisplayName} is out of reach."));
                        return;
                    }

                    if (!ContinuousSpatialTargeting.HasSight(runner, State.Area, eye, wt))
                    {
                        facts.Add(new RefusedFact($"{resolved.Copy.DisplayName} is blocked from view."));
                        return;
                    }
                }
            }
        }
        else if (place.Kind == Conditions.EntityPlaceKind.CorpseItem
            && Tactics.TacticsDomain.Find(State.Domains) is Tactics.TacticsState tactics)
        {
            Tactics.TacticalCorpse? corpse = tactics.Corpses.FirstOrDefault(c =>
                string.Equals(c.Area, place.AreaId, StringComparison.Ordinal)
                && string.Equals(c.Id, place.TargetId, StringComparison.Ordinal));
            long nowMs = Systemic.StimulusEngine.CurrentGameMs(runner);
            if (corpse is null || nowMs >= corpse.ExpiresAtMs)
            {
                facts.Add(new RefusedFact($"No item copy was found at place '{place.Key}'."));
                return;
            }

            if (continuous && contEye is SpatialVec3 eye)
            {
                string corpseKey = $"corpse:{place.AreaId}@{place.TargetId}";
                WorldTarget? wt = Rules.Domains.ResolveTarget(resolveCtx, corpseKey);
                if (wt is not null)
                {
                    if (ContinuousSpatialTargeting.DistanceToTarget(eye, wt) > 3.5)
                    {
                        facts.Add(new RefusedFact($"{corpse.Name}'s corpse is too far away to search."));
                        return;
                    }

                    if (!ContinuousSpatialTargeting.HasSight(runner, State.Area, eye, wt))
                    {
                        facts.Add(new RefusedFact($"{corpse.Name}'s corpse is blocked from view."));
                        return;
                    }
                }
            }
            else
            {
                double dist = Math.Sqrt(Math.Pow(corpse.X - (State.X + 0.5), 2) + Math.Pow(corpse.Y - (State.Y + 0.5), 2));
                if (dist > 1.75)
                {
                    facts.Add(new RefusedFact($"{corpse.Name}'s corpse is too far away to search."));
                    return;
                }
            }
        }

        ItemCopy picked = resolved.Copy;
        if (!WorldInteraction.TryStowIntoPartyPack(runner, picked, out string? refusal, preferredMember: member))
        {
            facts.Add(new RefusedFact(refusal ?? "every party member's pack is full."));
            return;
        }

        resolved.Take();
        if (place.Kind == Conditions.EntityPlaceKind.CorpseItem
            && place.ContainerPath.Count == 0
            && Tactics.TacticsDomain.Find(State.Domains) is Tactics.TacticsState tState
            && tState.Corpses.FirstOrDefault(c => string.Equals(c.Area, place.AreaId, StringComparison.Ordinal) && string.Equals(c.Id, place.TargetId, StringComparison.Ordinal)) is Tactics.TacticalCorpse emptyCorpse
            && emptyCorpse.Items.Count == 0
            && emptyCorpse.Currency.Count == 0)
        {
            tState.Corpses.Remove(emptyCorpse);
            State.Features.ActorConditions.Remove(Tactics.TacticsTargetProvider.CorpsePlace(emptyCorpse.Area, emptyCorpse.Id));
        }

        string who = member is int m && m >= 1 && m <= State.Party.Count
            ? State.Party[m - 1].Name
            : (State.Party.Count > 0 ? State.Party[0].Name : "The party");
        facts.Add(new TextFact($"{who} picks up {picked.DisplayName}."));
        SyncWeightedTriggers(State.Area, dice, facts);
    }

    internal void ThrowItem(int? member, string itemOrPlace, string? directionToken, DiceRoller dice, List<PlayFact> facts)
    {
        Facing direction = State.Facing;
        if (!string.IsNullOrWhiteSpace(directionToken) && !Facings.TryParse(directionToken, out direction))
        {
            facts.Add(new RefusedFact($"'{directionToken}' is not a direction: {string.Join(", ", Facings.Names)}."));
            return;
        }

        if (!TryResolveThrowerAndPackCopy(member, itemOrPlace, facts, out Character actor, out Pack pack, out int cellIndex, out ItemCopy copy))
        {
            return;
        }

        if (DefeatedRule.Holds(Rules, actor))
        {
            facts.Add(new RefusedFact($"{actor.Name} is unable to act."));
            return;
        }

        if (PreventingCondition(actor) is Definition preventing)
        {
            facts.Add(new RefusedFact($"{actor.Name} cannot act while {preventing.Name.ToLowerInvariant()}."));
            return;
        }

        if (ContinuousAreaConfig.IsContinuous(State.Area) && string.IsNullOrWhiteSpace(directionToken))
        {
            pack.RemoveAt(cellIndex);
            DropCopyIntoWorld(copy, actor.Name, facts);
            SyncWeightedTriggers(State.Area, dice, facts);
            return;
        }

        // Trace the flight path before the item leaves the pack.
        Definition landArea = State.Area;
        AreaMap map = runner.Grid.Map(landArea);
        int cx = State.X;
        int cy = State.Y;
        bool hitWall = false;
        bool fellInPit = false;
        List<string> crossedIllusions = [];

        for (int step = 0; step < MaxThrowDistance; step++)
        {
            Edge rawEdge = map.EdgeOf(cx, cy, direction);
            Edge effectiveEdge = AreaMap.EffectiveEdge(runner.Grid.EdgeFor(map, cx, cy, direction), direction);
            if (rawEdge == Edge.Illusory && effectiveEdge == Edge.Illusory)
            {
                crossedIllusions.Add(State.EdgeKey(landArea, new AreaEdge(cx, cy, direction)));
            }
            else if (effectiveEdge != Edge.Open)
            {
                hitWall = true;
                break;
            }

            (int nx, int ny) = map.StepFrom(cx, cy, direction);
            if (!map.Contains(nx, ny))
            {
                hitWall = true;
                break;
            }

            if (Rules.AreaTilemaps.TryGetValue(landArea, out ResolvedTilemap? tilemap)
                && !runner.Grid.IsTilemapCellPassable(landArea, tilemap, nx, ny, out _))
            {
                hitWall = true;
                break;
            }

            cx = nx;
            cy = ny;

            if (ActivePitAt(landArea, cx, cy) is ActivePitInfo pit)
            {
                fellInPit = true;
                landArea = pit.TargetArea;
                cx = pit.DestX;
                cy = pit.DestY;
                break;
            }
        }

        pack.RemoveAt(cellIndex);
        foreach (string illusionKey in crossedIllusions)
        {
            if (State.FoundIllusions.Add(illusionKey))
            {
                facts.Add(new TextFact($"The thrown {copy.DisplayName} passes straight through an illusory wall!"));
            }
        }

        AddFloorItemToState(State, landArea, cx, cy, copy);
        if (fellInPit)
        {
            facts.Add(new TextFact($"{actor.Name} throws {copy.DisplayName} {Facings.Name(direction)}; it plunges down an open pit into {landArea.Name}!"));
        }
        else if (hitWall)
        {
            facts.Add(new TextFact($"{actor.Name} throws {copy.DisplayName} {Facings.Name(direction)}; it bounces off a wall and lands at ({cx}, {cy})."));
        }
        else
        {
            facts.Add(new TextFact($"{actor.Name} throws {copy.DisplayName} {Facings.Name(direction)}; it lands at ({cx}, {cy})."));
        }

        SyncWeightedTriggers(landArea, dice, facts);
        if (landArea != State.Area)
        {
            SyncWeightedTriggers(State.Area, dice, facts);
        }
    }

    private bool TryResolveThrowerAndPackCopy(
        int? member,
        string itemOrPlace,
        List<PlayFact> facts,
        out Character actor,
        out Pack sourcePack,
        out int cellIndex,
        out ItemCopy copy)
    {
        actor = null!;
        sourcePack = null!;
        cellIndex = -1;
        copy = null!;

        if (member is int explicitMember)
        {
            if (!TryTakePackCopy(explicitMember, itemOrPlace, "throw", facts, out actor, out sourcePack, out cellIndex, out copy))
            {
                return false;
            }

            return true;
        }

        if (State.Party.Count == 0)
        {
            facts.Add(new RefusedFact("There is no party member here."));
            return false;
        }

        bool IsReady(Character c) => !DefeatedRule.Holds(Rules, c) && PreventingCondition(c) is null;

        if (runner.Packs.Shared)
        {
            Character? ready = State.Party.FirstOrDefault(IsReady) ?? State.Party[0];
            if (!TryLocateItemInPack(ready, itemOrPlace, "throw", facts, out sourcePack, out cellIndex, out copy))
            {
                return false;
            }

            actor = ready;
            return true;
        }

        // Prefer a ready member carrying the item; fall back to any carrier so the caller gets the specific refusal (defeated/recovering).
        Character? fallback = null;
        Pack? fallbackPack = null;
        int fallbackCell = -1;
        ItemCopy? fallbackCopy = null;
        for (int i = 0; i < State.Party.Count; i++)
        {
            Character candidate = State.Party[i];
            List<PlayFact> probe = [];
            if (!TryLocateItemInPack(candidate, itemOrPlace, "throw", probe, out Pack candPack, out int candCell, out ItemCopy candCopy))
            {
                continue;
            }

            if (IsReady(candidate))
            {
                actor = candidate;
                sourcePack = candPack;
                cellIndex = candCell;
                copy = candCopy;
                return true;
            }

            if (fallback is null)
            {
                fallback = candidate;
                fallbackPack = candPack;
                fallbackCell = candCell;
                fallbackCopy = candCopy;
            }
        }

        if (fallback is not null)
        {
            actor = fallback;
            sourcePack = fallbackPack!;
            cellIndex = fallbackCell;
            copy = fallbackCopy!;
            return true;
        }

        facts.Add(new RefusedFact($"No party member carries '{itemOrPlace}' in their pack."));
        return false;
    }

    /// <summary>A condition on <paramref name="character"/> that keeps it from acting, unless it ends as this turn starts.</summary>
    private static Definition? PreventingCondition(Character character)
    {
        foreach (Definition condition in character.Conditions)
        {
            if (!condition.Json.TryGetProperty("prevents_actions", out JsonElement prevents) || !prevents.GetBoolean())
            {
                continue;
            }

            bool endsAtStart = condition.Json.TryGetProperty("rounds_end", out JsonElement endEl) && endEl.GetString() == "turn_start";
            if (endsAtStart && character.ActiveConditions.TryGetRounds(condition, out decimal rounds) && rounds <= 1)
            {
                continue;
            }

            return condition;
        }

        return null;
    }

    /// <summary>Returns all weighted pressure plates declared in <paramref name="area"/> (or the current area) with live depressed state.</summary>
    public IReadOnlyList<WeightedPlateInfo> ActiveWeightedPlates(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        if (!targetArea.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return [];
        }

        List<WeightedPlateInfo> plates = [];
        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            if (trigger.TryGetProperty("weight_triggered", out JsonElement wt) && wt.GetBoolean())
            {
                JsonElement at = trigger.GetProperty("at");
                string key = $"{targetArea.QualifiedId}@trigger:{index}";
                string? id = trigger.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
                plates.Add(new WeightedPlateInfo(index, at[0].GetInt32(), at[1].GetInt32(), State.PressedTriggers.Contains(key), id));
            }

            index++;
        }

        return plates;
    }

    /// <summary>Re-evaluates every <c>weight_triggered: true</c> pressure plate in <paramref name="area"/>.</summary>
    internal void SyncWeightedTriggers(Definition area, DiceRoller dice, List<PlayFact> facts)
    {
        if (State.Ended || runner.IsAwaitingInput() || !area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            if (State.Ended || runner.IsAwaitingInput())
            {
                break;
            }

            if (!trigger.TryGetProperty("weight_triggered", out JsonElement wt) || !wt.GetBoolean())
            {
                index++;
                continue;
            }

            string path = $"$.triggers[{index}]";
            JsonElement at = trigger.GetProperty("at");
            int tx = at[0].GetInt32();
            int ty = at[1].GetInt32();
            bool hasWeight = (State.Area == area && State.X == tx && State.Y == ty)
                || FloorItemsAt(area, tx, ty).Count > 0
                || runner.Actors.At(area, tx, ty).Count > 0
                || Tactics.TacticsTargeting.BodyStandsAt(State, Rules, area, tx, ty);
            bool guardOk = !trigger.TryGetProperty("when", out _) || runner.IsTrue(area, $"{path}.when");
            bool shouldBePressed = hasWeight && guardOk;

            string key = $"{area.QualifiedId}@trigger:{index}";
            bool wasPressed = State.PressedTriggers.Contains(key);
            if (shouldBePressed && !wasPressed)
            {
                State.PressedTriggers.Add(key);
                runner.StepEvents.ApplyFloorTrigger(area, trigger, path, dice, facts);
            }
            else if (!shouldBePressed && wasPressed)
            {
                State.PressedTriggers.Remove(key);
                ReleaseWeightedTrigger(area, trigger, path, dice, facts);
            }

            index++;
        }
    }

    private void ReleaseWeightedTrigger(Definition area, JsonElement trigger, string path, DiceRoller dice, List<PlayFact> facts)
    {
        bool hasRelease = trigger.TryGetProperty("on_release", out JsonElement onRelease);
        bool releaseHandledDoor = hasRelease && onRelease.TryGetProperty("close", out _);
        bool releaseHandledCells = hasRelease && (onRelease.TryGetProperty("open_cells", out _) || onRelease.TryGetProperty("close_cells", out _) || onRelease.TryGetProperty("toggle_cells", out _) || onRelease.TryGetProperty("set_walls", out _) || onRelease.TryGetProperty("set_tiles", out _));

        if (hasRelease && onRelease.TryGetProperty("text", out JsonElement textEl))
        {
            facts.Add(new TextFact(textEl.GetString()!));
        }

        if (releaseHandledDoor)
        {
            runner.Doors.CloseDoorById(area, onRelease.GetProperty("close").GetString()!);
        }
        else if (trigger.TryGetProperty("open", out JsonElement openedDoorEl))
        {
            runner.Doors.CloseDoorById(area, openedDoorEl.GetString()!);
        }

        if (releaseHandledCells)
        {
            ApplyTriggerCellChanges(area, onRelease, dice, facts);
        }
        else
        {
            // Automatically reverse open_cells / close_cells applied when the plate was depressed.
            if (trigger.TryGetProperty("open_cells", out JsonElement openedCells))
            {
                foreach (JsonElement cell in openedCells.EnumerateArray())
                {
                    CloseCellOverride(area, cell[0].GetInt32(), cell[1].GetInt32());
                }
            }

            if (trigger.TryGetProperty("close_cells", out JsonElement closedCells))
            {
                foreach (JsonElement cell in closedCells.EnumerateArray())
                {
                    OpenCellOverride(area, cell[0].GetInt32(), cell[1].GetInt32(), dice, facts);
                }
            }

            if (trigger.TryGetProperty("set_walls", out JsonElement pushedWalls))
            {
                ReverseEdgeRewrites(area, pushedWalls, dice, facts);
            }
        }

        if (hasRelease && onRelease.TryGetProperty("set", out JsonElement releaseSet))
        {
            foreach (JsonProperty prop in releaseSet.EnumerateObject())
            {
                string valuePath = $"{path}.on_release.set.{prop.Name}";
                Definition variable = Rules.Reference(area, valuePath);
                Value value = runner.Evaluate(area, valuePath, dice);
                bool areaScoped = variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area";
                if (areaScoped)
                {
                    State.ValuesFor(area)[variable.Id] = value;
                }
                else
                {
                    State.Variables[variable.Id] = value;
                }

                facts.Add(new VariableFact(variable.Id, value));
            }
        }

        if (hasRelease && onRelease.TryGetProperty("event", out _))
        {
            runner.Chain.Run(Rules.Reference(area, $"{path}.on_release.event"), dice, facts);
        }
    }

    internal void OpenCellOverride(Definition area, int cx, int cy, DiceRoller? dice = null, List<PlayFact>? facts = null)
    {
        string cellKey = State.CellKey(area, cx, cy);
        State.ClosedCells.Remove(cellKey);
        State.OpenedCells.Add(cellKey);
        NotifyVoxelSupportLost(area, openedEdge: null, openedCell: (cx, cy), dice, facts);
    }

    internal void CloseCellOverride(Definition area, int cx, int cy)
    {
        string cellKey = State.CellKey(area, cx, cy);
        State.OpenedCells.Remove(cellKey);
        if (area.Json.TryGetProperty("map", out _)
            || runner.Grid.IsTilemapCellConditional(area, cx, cy)
            || runner.Grid.IsTilemapCellPassableWithoutOverrides(area, cx, cy))
        {
            State.ClosedCells.Add(cellKey);
        }
    }

    internal void SetEdgeOverride(Definition area, AreaEdge edge, Edge target, DiceRoller? dice = null, List<PlayFact>? facts = null)
    {
        string key = State.EdgeKey(area, edge);
        State.EdgeOverrides[key] = target;
        State.OpenedDoors.Remove(key);
        State.FoundSecrets.Remove(key);
        State.FoundIllusions.Remove(key);
        State.Features.LockedDoors.Remove(key);
        State.Features.UnlockedDoors.Remove(key);
        if (target is Edge.Open or Edge.Door)
        {
            NotifyVoxelSupportLost(area, openedEdge: edge, openedCell: null, dice, facts);
        }
    }

    private void NotifyVoxelSupportLost(Definition area, AreaEdge? openedEdge, (int X, int Y)? openedCell, DiceRoller? dice, List<PlayFact>? facts)
    {
        if (dice is null || facts is null || !Rules.Domains.EventPoints.Contains(RpgHooks.VoxelSupportLost))
        {
            return;
        }

        (int Dx, int Dy) edgeDelta = openedEdge is AreaEdge e ? Facings.Step(e.Facing) : (0, 0);
        string? edgeFaceA = openedEdge is AreaEdge ea ? Facings.Name(ea.Facing) : null;
        string? edgeFaceB = openedEdge is AreaEdge eb ? Facings.Name(Facings.Opposite(eb.Facing)) : null;

        bool MatchesMount(JsonElement entry, out int wallX, out int wallY, out string face, out double px, out double py, out double pz)
        {
            wallX = 0;
            wallY = 0;
            face = "";
            px = 0;
            py = 0;
            pz = 0;
            if (!entry.TryGetProperty("wall_mount", out JsonElement wm) || wm.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!wm.TryGetProperty("at", out JsonElement atEl) || atEl.ValueKind != JsonValueKind.Array || atEl.GetArrayLength() < 2
                || !wm.TryGetProperty("wall_cell", out JsonElement wcEl) || wcEl.ValueKind != JsonValueKind.Array || wcEl.GetArrayLength() < 2
                || !wm.TryGetProperty("face", out JsonElement faceEl) || faceEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            int atX = atEl[0].GetInt32();
            int atY = atEl[1].GetInt32();
            wallX = wcEl[0].GetInt32();
            wallY = wcEl[1].GetInt32();
            face = faceEl.GetString()!;

            bool hit = false;
            if (openedCell is (int cx, int cy) && wallX == cx && wallY == cy)
            {
                hit = true;
            }
            else if (openedEdge is AreaEdge edge)
            {
                int nx = edge.X + edgeDelta.Dx;
                int ny = edge.Y + edgeDelta.Dy;
                if ((atX == edge.X && atY == edge.Y && string.Equals(face, edgeFaceA, StringComparison.OrdinalIgnoreCase))
                    || (atX == nx && atY == ny && string.Equals(face, edgeFaceB, StringComparison.OrdinalIgnoreCase)))
                {
                    hit = true;
                }
            }

            if (!hit)
            {
                return false;
            }

            if (entry.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() >= 3)
            {
                px = posEl[0].GetDouble();
                py = posEl[1].GetDouble();
                pz = posEl[2].GetDouble();
            }
            else
            {
                px = atX + 0.5;
                py = atY + 0.5;
                pz = 0.0;
            }

            return true;
        }

        void ScanList(JsonElement list, string kind)
        {
            if (list.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement entry in list.EnumerateArray())
            {
                if (!entry.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if (MatchesMount(entry, out int wallX, out int wallY, out string face, out double px, out double py, out double pz))
                {
                    runner.RaiseVoxelSupportLost(idEl.GetString()!, kind, area, px, py, pz, wallX, wallY, face, dice, facts);
                }
            }
        }

        if (area.Json.TryGetProperty("interactables", out JsonElement interactables))
        {
            ScanList(interactables, "interactable");
        }

        if (area.Json.TryGetProperty("lights", out JsonElement areaLights))
        {
            ScanList(areaLights, "light");
        }

        if (area.Json.TryGetProperty("place_mesh", out JsonElement placeMesh)
            && placeMesh.ValueKind == JsonValueKind.Object
            && placeMesh.TryGetProperty("lights", out JsonElement pmLights))
        {
            ScanList(pmLights, "light");
        }

        Definition? areaTactics = Rules.OfType(Tactics.TacticsTypes.Tactics)
            .FirstOrDefault(t => Rules.Reference(t, "$.area") == area);
        if (areaTactics is not null && areaTactics.Json.TryGetProperty("bodies", out JsonElement bodies))
        {
            ScanList(bodies, "body");
        }
    }

    internal int ApplyEdgeRewrites(Definition area, JsonElement entries, Definition owner, string basePath, DiceRoller? dice = null, List<PlayFact>? facts = null)
    {
        AreaMap map = runner.Grid.Map(area);
        int changed = 0;
        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            AreaEdge? resolved = ResolveRewriteEdge(area, entry, owner, $"{basePath}[{index}]");
            index++;
            if (resolved is not AreaEdge edge || !map.Contains(edge.X, edge.Y) || !map.ContainsEdge(edge.X, edge.Y, edge.Facing))
            {
                continue;
            }

            Edge target;
            if (entry.TryGetProperty("toggle", out JsonElement toggleEl) && toggleEl.GetBoolean())
            {
                Edge current = runner.Grid.EdgeFor(area, map, edge.X, edge.Y, edge.Facing);
                Edge closedEdge = entry.TryGetProperty("closed_edge", out JsonElement closedEl) && EdgeNames.TryParse(closedEl.GetString(), out Edge parsedClosed)
                    ? parsedClosed
                    : Edge.Wall;
                target = current == Edge.Open ? closedEdge : Edge.Open;
            }
            else if (entry.TryGetProperty("edge", out JsonElement edgeEl) && EdgeNames.TryParse(edgeEl.GetString(), out Edge parsed))
            {
                target = parsed;
            }
            else
            {
                continue;
            }

            SetEdgeOverride(area, edge, target, dice, facts);
            changed++;
        }

        return changed;
    }

    private void ReverseEdgeRewrites(Definition area, JsonElement entries, DiceRoller? dice = null, List<PlayFact>? facts = null)
    {
        AreaMap map = runner.Grid.Map(area);
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            AreaEdge? resolved = TryResolveRewriteEdge(area, entry);
            if (resolved is not AreaEdge edge || !map.Contains(edge.X, edge.Y) || !map.ContainsEdge(edge.X, edge.Y, edge.Facing))
            {
                continue;
            }

            if (entry.TryGetProperty("toggle", out JsonElement toggleEl) && toggleEl.GetBoolean())
            {
                Edge current = runner.Grid.EdgeFor(area, map, edge.X, edge.Y, edge.Facing);
                Edge closedEdge = entry.TryGetProperty("closed_edge", out JsonElement closedEl) && EdgeNames.TryParse(closedEl.GetString(), out Edge parsedClosed)
                    ? parsedClosed
                    : Edge.Wall;
                SetEdgeOverride(area, edge, current == Edge.Open ? closedEdge : Edge.Open, dice, facts);
            }
            else if (entry.TryGetProperty("edge", out JsonElement edgeEl) && EdgeNames.TryParse(edgeEl.GetString(), out Edge pushed))
            {
                Edge reversed = pushed == Edge.Open ? map.EdgeOf(edge.X, edge.Y, edge.Facing) : Edge.Open;
                SetEdgeOverride(area, edge, reversed, dice, facts);
            }
        }
    }

    private static AreaEdge? ResolveRewriteEdge(Definition area, JsonElement entry, Definition owner, string path)
    {
        if (entry.TryGetProperty("id", out JsonElement idEl) && !string.IsNullOrWhiteSpace(idEl.GetString()))
        {
            string id = idEl.GetString()!;
            return GridExploration.FindNamedEdge(area, id)
                ?? throw new RuleFailure(new ModuleDiagnostic("event.set_walls", $"Area {area.QualifiedId} has no named edge or door '{id}'.", owner.Module, owner.File, $"{path}.id"));
        }

        return TryResolveRewriteEdge(area, entry);
    }

    private static AreaEdge? TryResolveRewriteEdge(Definition area, JsonElement entry)
    {
        if (entry.TryGetProperty("id", out JsonElement idEl) && !string.IsNullOrWhiteSpace(idEl.GetString()))
        {
            return GridExploration.FindNamedEdge(area, idEl.GetString()!);
        }

        if (entry.TryGetProperty("at", out JsonElement atEl)
            && entry.TryGetProperty("facing", out JsonElement facingEl)
            && Facings.TryParse(facingEl.GetString()!, out Facing facing))
        {
            return new AreaEdge(atEl[0].GetInt32(), atEl[1].GetInt32(), facing);
        }

        return null;
    }

    internal int ApplyTileRewrites(Definition defaultArea, JsonElement tilesEl, Definition owner, string listPath)
    {
        int changed = 0;
        int idx = 0;
        foreach (JsonElement entry in tilesEl.EnumerateArray())
        {
            string path = $"{listPath}[{idx}]";
            idx++;
            Definition area = entry.TryGetProperty("area", out _)
                ? Rules.Reference(owner, $"{path}.area")
                : defaultArea;
            int? atX = null;
            int? atY = null;
            if (entry.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() >= 2)
            {
                atX = atEl[0].GetInt32();
                atY = atEl[1].GetInt32();
            }

            string? direction = entry.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String
                ? dirEl.GetString()
                : null;
            int distance = entry.TryGetProperty("distance", out JsonElement distEl) && distEl.TryGetInt32(out int dv)
                ? Math.Max(0, dv)
                : string.Equals(direction, "here", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            string? tileToken = entry.TryGetProperty("tile", out JsonElement tileEl) && tileEl.ValueKind == JsonValueKind.String
                ? tileEl.GetString()
                : null;
            bool clear = entry.TryGetProperty("clear", out JsonElement clearEl) && clearEl.ValueKind == JsonValueKind.True;
            if (ApplyTileRewrite(area, atX, atY, direction, distance, tileToken, clear))
            {
                changed++;
            }
        }

        return changed;
    }

    internal bool ApplyTileRewrite(Definition area, int? atX, int? atY, string? direction, int distance, string? tileToken, bool clear)
    {
        if (!Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            return false;
        }

        int x;
        int y;
        if (atX is int ex && atY is int ey)
        {
            x = ex;
            y = ey;
        }
        else if (!string.IsNullOrWhiteSpace(direction))
        {
            (x, y) = ResolveDirectionalCell(area, tilemap, direction!, distance);
        }
        else
        {
            x = State.X;
            y = State.Y;
        }

        bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
        if (wrap)
        {
            x = ((x % tilemap.Width) + tilemap.Width) % tilemap.Width;
            y = ((y % tilemap.Height) + tilemap.Height) % tilemap.Height;
        }
        else if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return false;
        }

        string cellKey = State.CellKey(area, x, y);
        if (clear || tileToken is null)
        {
            State.OpenedCells.Remove(cellKey);
            State.ClosedCells.Remove(cellKey);
            return State.TileOverrides.Remove(cellKey);
        }

        if (!tilemap.TryFindGlyph(tileToken, out TileGlyph? resolved) || resolved is null)
        {
            return false;
        }

        State.OpenedCells.Remove(cellKey);
        State.ClosedCells.Remove(cellKey);
        State.TileOverrides[cellKey] = resolved.Glyph;
        return true;
    }

    internal (int X, int Y) ResolveDirectionalCell(Definition area, ResolvedTilemap tilemap, string direction, int distance)
    {
        int x = State.X;
        int y = State.Y;
        string lower = direction.Trim().ToLowerInvariant();
        if (lower == "here" || distance <= 0)
        {
            return (x, y);
        }

        Facing? resolvedFacing = lower switch
        {
            "north" => Facing.North,
            "east" => Facing.East,
            "south" => Facing.South,
            "west" => Facing.West,
            "facing" or "forward" => State.Facing,
            "back" or "behind" => Facings.Opposite(State.Facing),
            "left" => Facings.Turn(State.Facing, -1),
            "right" => Facings.Turn(State.Facing, 1),
            _ => null,
        };
        if (resolvedFacing is not Facing dir)
        {
            return (x, y);
        }

        (int dx, int dy) = dir switch
        {
            Facing.North => (0, -1),
            Facing.East => (1, 0),
            Facing.South => (0, 1),
            _ => (-1, 0),
        };
        x += dx * distance;
        y += dy * distance;
        bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
        if (wrap)
        {
            x = ((x % tilemap.Width) + tilemap.Width) % tilemap.Width;
            y = ((y % tilemap.Height) + tilemap.Height) % tilemap.Height;
        }

        return (x, y);
    }

    internal int ApplyTriggerCellChanges(Definition area, JsonElement container, DiceRoller? dice = null, List<PlayFact>? facts = null)
    {
        int cellsChanged = 0;
        if (container.TryGetProperty("set_walls", out JsonElement setWalls))
        {
            ApplyEdgeRewrites(area, setWalls, area, "$.set_walls", dice, facts);
        }

        if (container.TryGetProperty("set_tiles", out JsonElement setTiles))
        {
            cellsChanged += ApplyTileRewrites(area, setTiles, area, "$.set_tiles");
        }

        if (container.TryGetProperty("open_cells", out JsonElement openCells))
        {
            foreach (JsonElement cell in openCells.EnumerateArray())
            {
                OpenCellOverride(area, cell[0].GetInt32(), cell[1].GetInt32(), dice, facts);
                cellsChanged++;
            }
        }

        if (container.TryGetProperty("close_cells", out JsonElement closeCells))
        {
            foreach (JsonElement cell in closeCells.EnumerateArray())
            {
                CloseCellOverride(area, cell[0].GetInt32(), cell[1].GetInt32());
                cellsChanged++;
            }
        }

        if (container.TryGetProperty("toggle_cells", out JsonElement toggleCells))
        {
            bool isEdgeWallMap = area.Json.TryGetProperty("map", out _);
            AreaMap map = runner.Grid.Map(area);
            foreach (JsonElement cell in toggleCells.EnumerateArray())
            {
                int cx = cell[0].GetInt32();
                int cy = cell[1].GetInt32();
                string cellKey = State.CellKey(area, cx, cy);
                if (isEdgeWallMap)
                {
                    bool defaultOpen = HasAnyNonWallInteriorEdge(map, cx, cy);
                    bool currentlyOpen = !State.ClosedCells.Contains(cellKey)
                        && (State.OpenedCells.Contains(cellKey) || defaultOpen);
                    if (currentlyOpen)
                    {
                        CloseCellOverride(area, cx, cy);
                    }
                    else
                    {
                        OpenCellOverride(area, cx, cy, dice, facts);
                    }

                    cellsChanged++;
                    continue;
                }

                bool conditional = runner.Grid.IsTilemapCellConditional(area, cx, cy);
                bool defaultPassable = runner.Grid.IsTilemapCellPassableWithoutOverrides(area, cx, cy);
                bool openNow = !State.ClosedCells.Contains(cellKey)
                    && (State.OpenedCells.Contains(cellKey) || defaultPassable);
                if (openNow)
                {
                    State.OpenedCells.Remove(cellKey);
                    if (conditional || defaultPassable)
                    {
                        State.ClosedCells.Add(cellKey);
                    }
                }
                else
                {
                    State.ClosedCells.Remove(cellKey);
                    if (conditional || !defaultPassable)
                    {
                        State.OpenedCells.Add(cellKey);
                    }
                }

                cellsChanged++;
            }
        }

        return cellsChanged;
    }

    private static bool HasAnyNonWallInteriorEdge(AreaMap map, int x, int y)
    {
        foreach (Facing f in new[] { Facing.North, Facing.East, Facing.South, Facing.West })
        {
            (int dx, int dy) = Facings.Step(f);
            if (map.Contains(x + dx, y + dy) && map.EdgeOf(x, y, f) != Edge.Wall)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Consumes one copy of <paramref name="requiredItem"/> from party packs or equipment.</summary>
    internal bool TryConsumeCarriedItem(Definition requiredItem)
    {
        int sharedIdx = State.Inventory.IndexOf(requiredItem);
        if (sharedIdx >= 0)
        {
            State.Inventory.RemoveAt(sharedIdx);
            return true;
        }

        foreach (Character member in State.Party)
        {
            int packIdx = member.Pack.IndexOf(requiredItem);
            if (packIdx >= 0)
            {
                member.Pack.RemoveAt(packIdx);
                return true;
            }
        }

        foreach (Character member in State.Party)
        {
            int eqIdx = member.Equipment.IndexOf(requiredItem);
            if (eqIdx >= 0)
            {
                member.Equipment.RemoveAt(eqIdx);
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns the currently open vertical pit at <c>(x, y)</c> in <paramref name="area"/>, or null if none or closed.</summary>
    public ActivePitInfo? ActivePitAt(Definition area, int x, int y)
    {
        if (runner.Grid.CellOf(area, x, y) is not (JsonElement cell, int cellIndex)
            || !cell.TryGetProperty("pit", out JsonElement pit))
        {
            return null;
        }

        string path = $"$.cells[{cellIndex}].pit";
        if (pit.TryGetProperty("when", out _) && !runner.IsTrue(area, $"{path}.when"))
        {
            return null;
        }

        Definition targetArea = pit.TryGetProperty("to_area", out _)
            ? Rules.Reference(area, $"{path}.to_area")
            : area;
        int destX = x;
        int destY = y;
        if (pit.TryGetProperty("to_entry", out JsonElement entryEl))
        {
            JsonElement entry = targetArea.Json.GetProperty("entries").GetProperty(entryEl.GetString()!);
            JsonElement at = entry.GetProperty("at");
            destX = at[0].GetInt32();
            destY = at[1].GetInt32();
        }
        else if (pit.TryGetProperty("to_at", out JsonElement toAt))
        {
            destX = toAt[0].GetInt32();
            destY = toAt[1].GetInt32();
        }

        return new ActivePitInfo(cellIndex, x, y, targetArea, destX, destY);
    }

    /// <summary>Returns all currently active open pit cells in <paramref name="area"/> (or the current area).</summary>
    public IReadOnlyList<ActivePitInfo> ActivePitsInArea(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        if (!targetArea.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return [];
        }

        List<ActivePitInfo> result = [];
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            if (!cell.TryGetProperty("pit", out _))
            {
                continue;
            }

            JsonElement at = cell.GetProperty("at");
            if (ActivePitAt(targetArea, at[0].GetInt32(), at[1].GetInt32()) is ActivePitInfo info)
            {
                result.Add(info);
            }
        }

        return result;
    }

    internal bool TryTriggerCellPit(DiceRoller dice, List<PlayFact> facts)
    {
        Definition sourceArea = State.Area;
        if (ActivePitAt(sourceArea, State.X, State.Y) is not ActivePitInfo pit)
        {
            return false;
        }

        JsonElement pitJson = sourceArea.Json.GetProperty("cells")[pit.CellIndex].GetProperty("pit");
        string path = $"$.cells[{pit.CellIndex}].pit";
        string text = pitJson.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString())
            ? textEl.GetString()!
            : $"The party plummets through an open pit into {pit.TargetArea.Name}!";
        facts.Add(new TextFact(text));

        if (pitJson.TryGetProperty("damage", out _))
        {
            ApplyPitFallDamage(sourceArea, pitJson, path, dice, facts);
        }

        if (State.Ended)
        {
            return true;
        }

        State.Area = pit.TargetArea;
        State.X = pit.DestX;
        State.Y = pit.DestY;
        string pitEntryName = "";
        if (pitJson.TryGetProperty("to_entry", out JsonElement entryEl))
        {
            pitEntryName = entryEl.GetString()!;
            if (pit.TargetArea.Json.TryGetProperty("entries", out JsonElement entries)
                && entries.TryGetProperty(pitEntryName, out JsonElement entryObj)
                && entryObj.TryGetProperty("facing", out JsonElement facingEl)
                && Facings.TryParse(facingEl.GetString()!, out Facing parsedFacing))
            {
                State.Facing = parsedFacing;
            }
        }

        if (pit.TargetArea != sourceArea)
        {
            runner.Actors.SnapScheduled(State.Area);
        }

        runner.ClearPresentation();
        runner.SyncTactics(dice, facts);
        runner.Lighting.RecordExploredCells();
        facts.Add(new MovedFact(State.X, State.Y, State.Facing));
        SyncWeightedTriggers(sourceArea, dice, facts);
        if (pit.TargetArea != sourceArea)
        {
            SyncWeightedTriggers(pit.TargetArea, dice, facts);
            runner.RaiseAreaEntered(sourceArea.QualifiedId, pitEntryName, dice, facts);
        }

        return true;
    }

    private void ApplyPitFallDamage(Definition area, JsonElement pitJson, string path, DiceRoller dice, List<PlayFact> facts)
    {
        Definition? combatDef = DefeatedRule.DefaultCombat(Rules);
        Definition? track = pitJson.TryGetProperty("track", out _)
            ? Rules.Reference(area, $"{path}.track")
            : combatDef is not null
                ? Rules.Reference(combatDef, "$.track")
                : Rules.Tracks.Values.FirstOrDefault();
        if (track is null)
        {
            return;
        }

        string damageType = pitJson.TryGetProperty("damage_type", out JsonElement dtEl) ? dtEl.GetString()! : "physical";
        Evaluator evaluator = new(Rules, dice);
        CompiledExpression expr = Rules.Expression(area, $"{path}.damage");
        foreach (Character member in State.Party.Where(member => !DefeatedRule.Holds(Rules, member)))
        {
            Creature creature = Combatant.FromCharacter(Rules, member, live: true).Creature;
            Scope scope = runner.Operations.Scope(creature, null, area: area);
            decimal raw = Math.Max(0, evaluator.Evaluate(expr, scope).Number);
            decimal adjusted = evaluator.AdjustDamage(creature, null, damageType, raw);
            if (adjusted <= 0)
            {
                continue;
            }

            decimal applied = TrackOperations.Damage(evaluator, creature, track, adjusted);
            SceneOperations.Sync(member, creature);
            facts.Add(new TextFact($"{member.Name} takes {applied} {damageType} fall damage ({member.Tracks[track.Id].Current} {track.Name} left)."));
        }

        if (State.Party.Count > 0 && State.Party.All(member => DefeatedRule.Holds(Rules, member)))
        {
            runner.PartyStatus.Defeat(dice, facts);
        }
    }
}
