using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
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

    public string? DisplayToken { get; init; }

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

    /// <summary>Persists lazily-created <see cref="WorldObjectState"/> mutations (for example on runtime-spawned board objects).</summary>
    public Action? CommitObjectState { get; init; }

    /// <summary>Updates the underlying <see cref="Characters.ItemCopy"/> in place (pack, worn equipment, container, or floor).</summary>
    public Func<Func<ItemCopy, ItemCopy>, bool>? UpdateItemCopy { get; init; }

    /// <summary>Replaces this item or transforms this object into <paramref name="targetDefId"/>.</summary>
    public Func<string, bool>? TransformInto { get; init; }

    /// <summary>Optional owner-provided damage callback (for example routing tactical member damage and defeat through Tactics).</summary>
    public Func<CampaignRunner, Definition, decimal, string, DiceRoller, List<PlayFact>, bool>? ApplyTrackDamage { get; init; }

    /// <summary>Optional SDK-level callback invoked when a stimulus resolves on an SDK-registered target (such as Beacons).</summary>
    public Action<WorldStimulusDelivery>? OnStimulusDelivered { get; init; }

    /// <summary>Whether this holder can persist applied systemic conditions (false for delivery-only SDK targets with no WriteConditions callback).</summary>
    public bool CanStoreConditions { get; init; } = true;
}

/// <summary>
/// Unified stimulus delivery, condition lifecycle, material threshold-band / accumulation
/// evaluation, condition-owned lighting, and cross-area clock advancement over registered
/// <see cref="IWorldTargetProvider"/>s.
/// </summary>
public static class StimulusEngine
{
    /// <summary>Resolves <paramref name="place"/> to its live holder through the registered target providers, or null if absent.</summary>
    public static ResolvedEntity? Resolve(CampaignRunner runner, EntityPlace place, bool allowDice = true) => Resolve(runner, place.Key, allowDice);

    /// <summary>Resolves any canonical opaque <paramref name="placeKey"/> through its registered <see cref="IWorldTargetProvider"/>, or null if absent.</summary>
    public static ResolvedEntity? Resolve(CampaignRunner runner, string placeKey, bool allowDice = true)
    {
        if (string.IsNullOrWhiteSpace(placeKey))
        {
            return null;
        }

        CampaignContext ctx = new(runner, allowDice ? new DiceRoller(Kernel.Random.DeterministicRandom.Shared, runner.State.Seed, "target.resolve") : null, []);
        WorldTarget? target = runner.Rules.Domains.ResolveTarget(ctx, placeKey);
        return target is null ? null : FromWorldTarget(runner, target);
    }

    internal static ResolvedEntity FromWorldTarget(CampaignRunner runner, WorldTarget target)
    {
        if (target.OwnerPayload is ResolvedEntity coreResolved)
        {
            return coreResolved;
        }

        int? cellX = target.Position is WorldPoint p1 ? (int)Math.Floor(p1.X) : null;
        int? cellY = target.Position is WorldPoint p2 ? (int)Math.Floor(p2.Y) : null;
        EntityPlace ep = EntityPlace.TryParse(target.Place, out EntityPlace? parsed) && parsed is not null
            ? parsed
            : EntityPlace.Custom(target.Place, areaId: target.AreaId, targetId: target.LocalId, x: cellX ?? 0, y: cellY ?? 0);

        ConditionSet conds = new();
        if (target.ReadConditions is not null)
        {
            foreach (WorldTargetCondition snap in target.ReadConditions())
            {
                if (runner.Rules.Find(DefinitionTypes.Condition, snap.ConditionId, out _) is Definition cdef)
                {
                    ConditionExpiry expiry = snap.ExpiryKind switch
                    {
                        "game_ms" => ConditionExpiry.GameMs(snap.ExpiryLong),
                        "systemic_game_ms" => ConditionExpiry.SystemicGameMs(snap.ExpiryLong),
                        "days" => ConditionExpiry.Days(snap.ExpiryDecimal),
                        "steps" => ConditionExpiry.Steps(snap.ExpiryLong),
                        _ => ConditionExpiry.Permanent,
                    };
                    conds.Apply(cdef, expiry, snap.Values, snap.NextEmitGameMs, replaceExpiry: true);
                }
            }
        }

        return new ResolvedEntity
        {
            Place = ep,
            Name = target.Name,
            Kind = target.Kind,
            DisplayToken = target.DisplayToken ?? target.LocalId ?? target.Name,
            DefinitionId = target.DefinitionId,
            LocalId = target.LocalId,
            Tags = new HashSet<string>(target.Tags, StringComparer.OrdinalIgnoreCase),
            Conditions = conds,
            AreaId = target.AreaId,
            X = cellX,
            Y = cellY,
            WorldX = target.Position?.X,
            WorldY = target.Position?.Y,
            WorldZ = target.Position?.Z,
            OnStimulusDelivered = target.OnStimulusDelivered,
            CanStoreConditions = target.WriteConditions is not null,
            CommitConditions = target.WriteConditions is not null
                ? updated =>
                {
                    List<WorldTargetCondition> snapshots = new(updated.Entries.Count);
                    foreach (ActiveCondition entry in updated.Entries)
                    {
                        string expKind = entry.Expiry.Kind switch
                        {
                            ConditionExpiryKind.GameMs => "game_ms",
                            ConditionExpiryKind.SystemicGameMs => "systemic_game_ms",
                            ConditionExpiryKind.Days => "days",
                            ConditionExpiryKind.Steps => "steps",
                            _ => "permanent",
                        };
                        Dictionary<string, decimal>? vals = entry.Values.Count > 0
                            ? new Dictionary<string, decimal>(entry.Values, StringComparer.Ordinal)
                            : null;
                        snapshots.Add(new WorldTargetCondition(
                            entry.Condition.QualifiedId,
                            expKind,
                            entry.Expiry.LongValue,
                            entry.Expiry.DecimalValue,
                            entry.NextEmitGameMs,
                            vals));
                    }

                    target.WriteConditions(snapshots);
                }
                : null,
        };
    }

    /// <summary>Rebuilds the derived cross-area due-time index from every registered <see cref="IWorldTargetProvider"/>.</summary>
    public static void RebuildIndex(CampaignRunner runner, ConditionClockIndex index)
    {
        index.MarkDirty();
        index.TurnMs = Combat.DefeatedRule.RoundMs(runner.Rules) is decimal roundMs ? Math.Max(1, (long)roundMs) : null;
        CampaignContext ctx = new(runner, new DiceRoller(Kernel.Random.DeterministicRandom.Shared, runner.State.Seed, "target.index"), []);
        foreach (string placeKey in runner.Rules.Domains.EnumerateAllTargetPlaces(ctx))
        {
            if (Resolve(runner, placeKey) is ResolvedEntity holder && holder.Conditions.Count > 0)
            {
                Reindex(runner, index, holder);
            }
        }

        index.MarkBuilt();
    }

    /// <summary>Works out again when <paramref name="holder"/>'s conditions next have something to do.</summary>
    private static void Reindex(CampaignRunner runner, ConditionClockIndex index, ResolvedEntity holder)
    {
        if (ConditionClockIndex.IsCreaturePlace(holder.Place.Key))
        {
            index.ScheduleTurns(holder.Conditions, CurrentGameMs(runner), holder.Character is Characters.Character character && runner.State.IsFighting(character));
        }

        index.Update(holder.Place.Key, holder.Conditions);
    }

    /// <summary>
    /// Runs the turn effects due by <paramref name="nowMs"/> of the conditions <paramref name="holder"/> has with
    /// <c>"outside_combat": "continue"</c>: what a turn in a fight does at its start, then at its end. The fallen
    /// take theirs only where the combat's <c>downed_conditions</c> says so.
    /// </summary>
    private static void RunTurnEffects(CampaignRunner runner, ResolvedEntity holder, long nowMs, ConditionClockIndex index, DiceRoller dice, List<PlayFact> facts)
    {
        foreach (ActiveCondition due in holder.Conditions.Entries.Where(entry => entry.NextTurnMs <= nowMs).ToList())
        {
            Definition condition = due.Condition;
            due.NextTurnMs = checked(due.NextTurnMs!.Value + index.TurnMs!.Value);
            foreach (string path in new[] { "$.each_turn", "$.end_of_turn" })
            {
                if (condition.Json.TryGetProperty(path[2..], out JsonElement operations)
                    && !runner.State.Ended
                    && holder.Conditions.Contains(condition))
                {
                    RunTurnOperations(runner, holder, condition, path, operations, dice, facts);
                }
            }
        }
    }

    private static void RunTurnOperations(CampaignRunner runner, ResolvedEntity holder, Definition condition, string path, JsonElement operations, DiceRoller dice, List<PlayFact> facts)
    {
        CampaignContext context = new(runner, dice, facts);
        bool downedToo = Combat.DefeatedRule.DownedConditions(runner.Rules);
        if (Tactics.TacticsTargetProvider.TryParseMemberPlace(holder.Place.Key, out string areaId, out _, out string memberId))
        {
            Tactics.TacticalWorld? there = Tactics.TacticalWorld.OpenForArea(context, areaId, Tactics.TacticsDomain.Find(runner.State.Domains)!.Now(runner.State.Clock));
            there?.Operate(memberId, condition, path);
            return;
        }

        if (holder.Character is not Characters.Character character || (!downedToo && Combat.DefeatedRule.Holds(runner.Rules, character)))
        {
            return;
        }

        if (runner.State.Party.Contains(character)
            && Tactics.TacticalWorld.Open(context, Tactics.TacticsDomain.Find(runner.State.Domains)?.Now(runner.State.Clock) ?? 0) is Tactics.TacticalWorld world
            && world.ActorById(character.Id) is not null)
        {
            world.Operate(character.Id, condition, path);
            return;
        }

        runner.Operations.Apply(condition, path, operations, character, runner.State.Party.IndexOf(character) + 1, dice, facts, durationDays: null);
    }

    /// <summary>Ensures any <c>area.objects[].conditions</c> and <c>area.interactables[].conditions</c> authored on <paramref name="area"/> are applied once on area init.</summary>
    public static void InitializeAreaConditions(CampaignRunner runner, Definition area, ConditionClockIndex index)
    {
        long nowMs = CurrentGameMs(runner);
        if (area.Json.TryGetProperty("objects", out JsonElement objects) && objects.ValueKind == JsonValueKind.Array)
        {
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

        if (area.Json.TryGetProperty("interactables", out JsonElement interactables) && interactables.ValueKind == JsonValueKind.Array)
        {
            WorldInteractionState wiState = WorldInteractionDomain.StateOf(runner.State.Domains);
            foreach (JsonElement item in interactables.EnumerateArray())
            {
                if (!item.TryGetProperty("conditions", out JsonElement condsEl) || condsEl.ValueKind != JsonValueKind.Array || condsEl.GetArrayLength() == 0)
                {
                    continue;
                }

                string id = item.GetProperty("id").GetString()!;
                string key = WorldInteractionState.Key(area.QualifiedId, id);
                if (wiState.InitializedConditions.Contains(key) || wiState.Conditions.ContainsKey(key))
                {
                    wiState.InitializedConditions.Add(key);
                    continue;
                }

                string placeKey = WorldInteractionTargetProvider.InteractablePlace(area.QualifiedId, id);
                EntityPlace place = EntityPlace.Custom(placeKey, areaId: area.QualifiedId, targetId: id);
                if (Resolve(runner, place) is null)
                {
                    // Inactive/guarded or already-consumed interactable: wait until it becomes eligible
                    // before marking its initial conditions as seeded.
                    continue;
                }

                wiState.InitializedConditions.Add(key);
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
        if (holder is null || !holder.CanStoreConditions)
        {
            return false;
        }

        long? durMs = explicitDurationMs ?? SystemicDefinitions.DefaultDurationMsOf(condition, values);
        ConditionExpiry expiry = durMs is long d && d >= 0
            ? ConditionExpiry.SystemicGameMs(checked(nowMs + d))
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
        Reindex(runner, index, holder);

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
        if (holder is null || !holder.CanStoreConditions || !holder.Conditions.Remove(condition))
        {
            return false;
        }

        holder.CommitConditions?.Invoke(holder.Conditions);
        Reindex(runner, index, holder);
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
        bool applyCreatureTrackDamage = true) =>
        DeliverStimulusCore(
            runner,
            stimulus,
            rawAmount,
            targetPlace,
            sourcePlace,
            nowMs,
            dice,
            index,
            facts,
            applyCreatureTrackDamage,
            visitedPlaces: null,
            expandedContentsHolders: null);

    internal static decimal DeliverStimulusCore(
        CampaignRunner runner,
        Definition stimulus,
        decimal rawAmount,
        EntityPlace targetPlace,
        EntityPlace? sourcePlace,
        long nowMs,
        DiceRoller dice,
        ConditionClockIndex index,
        List<PlayFact> facts,
        bool applyCreatureTrackDamage,
        HashSet<string>? visitedPlaces,
        HashSet<string>? expandedContentsHolders)
    {
        visitedPlaces ??= new HashSet<string>(StringComparer.Ordinal);
        if (!visitedPlaces.Add(targetPlace.Key))
        {
            return 0m;
        }

        ResolvedEntity? holder = Resolve(runner, targetPlace);
        if (holder is null || rawAmount <= 0m)
        {
            return 0m;
        }

        // Capture recipient's area & spatial pose BEFORE delivery effects (e.g. fatal party defeat & respawn).
        // Providers already populate each recipient's exact live pose (including physical party companions).
        string? capturedAreaId = holder.AreaId;
        double? capturedPosX = holder.WorldX ?? holder.X;
        double? capturedPosY = holder.WorldY ?? holder.Y;
        double? capturedPosZ = holder.WorldZ ?? (capturedPosX is not null && capturedPosY is not null ? 0.0 : null);
        if (capturedPosX is null
            && holder.Place.Kind is EntityPlaceKind.PartyMember or EntityPlaceKind.WornItem or EntityPlaceKind.PackItem
            && ContinuousWorldDomain.IsActive(runner.State)
            && ContinuousWorldDomain.Find(runner.State.Domains) is ContinuousPoseState prePose)
        {
            capturedPosX = prePose.X;
            capturedPosY = prePose.Y;
            capturedPosZ = prePose.Z;
        }

        RuleSet rules = runner.Rules;
        List<Definition> materials = BoundMaterialsOf(rules, holder.Tags);

        // Phase 1: Non-flooring effective stimulus magnitude through existing damage_type modifiers,
        // threading each live ItemCopy so item.state.* modifiers evaluate identically to AdjustDamage.
        List<(Definition Source, ItemCopy? Item)> modifierEntries = [];
        if (holder.Creature is Creature creature)
        {
            modifierEntries.AddRange(creature.ModifierEntries());
        }
        else
        {
            if (holder.ItemCopy is ItemCopy targetItemCopy)
            {
                modifierEntries.Add((targetItemCopy.Item, targetItemCopy));
            }

            foreach (ActiveCondition active in holder.Conditions.Entries)
            {
                modifierEntries.Add((active.Condition, null));
            }
        }

        foreach (Definition mat in materials)
        {
            modifierEntries.Add((mat, null));
        }

        Evaluator evaluator = new(rules, dice);
        decimal effective = evaluator.AdjustStimulus(
            stimulus.Id,
            rawAmount,
            modifierEntries,
            holder.Creature,
            null,
            src => holder.Conditions.TryGetValues(src, out IReadOnlyDictionary<string, decimal> vals) ? vals : null);

        facts.Add(new StimulusDeliveredFact(stimulus.QualifiedId, rawAmount, effective, targetPlace.Key, holder.Name, sourcePlace?.Key));
        if (effective <= 0m)
        {
            // Even when this holder is immune (effective == 0), independent boundary recipients
            // (for example an exposed held torch on a fire-immune wearer) start from the incoming rawAmount.
            PropagateBoundaryExposure(runner, holder, stimulus, rawAmount, sourcePlace, nowMs, dice, index, facts, visitedPlaces, expandedContentsHolders);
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
                ConditionExpiry exp = durMs is long d ? ConditionExpiry.SystemicGameMs(checked(nowMs + d)) : ConditionExpiry.Permanent;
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
            Reindex(runner, index, holder);
        }

        // Phase 3: Consult bound materials' `catches` threshold bands (highest met at_least wins; scoped to recipient's area, #12014).
        if (!transformed && holder.CanStoreConditions && materials.Count > 0)
        {
            Definition? recipientArea = ResolveScopeArea(runner, holder);
            List<(Definition Material, MaterialCatchSpec Catch)> matchedCatches = SelectBestMaterialCatches(runner, materials, stimulus, effective, recipientArea);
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
                            ConditionExpiry exp = durMs is long d ? ConditionExpiry.SystemicGameMs(checked(nowMs + d)) : ConditionExpiry.Permanent;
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
                    Reindex(runner, index, holder);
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
                if (holder.ApplyTrackDamage is not null)
                {
                    holder.ApplyTrackDamage(runner, track, floored, stimulus.Id, dice, facts);
                }
                else
                {
                    TrackOperations.Damage(evaluator, targetCreature, track, floored);
                    if (holder.Character is Character ch)
                    {
                        int memberNumber = runner.State.Party.IndexOf(ch) + 1;
                        facts.Add(new SceneDamageFact(memberNumber, ch.Name, track, floored, targetCreature.Track(track.Id).Current ?? 0m, stimulus.Id));
                        if (runner.State.PendingCombat is null
                            && Domains.Tactics.TacticsArea.Find(runner.Rules, runner.State.Area.QualifiedId)?.Party is null)
                        {
                            runner.PartyStatus.CheckNonCombatPartyDefeat(dice, facts);
                        }
                    }
                }
            }
        }

        // Phase 5: Notify SDK-registered target providers (for example SDK-only domains like Beacons).
        if (holder.OnStimulusDelivered is not null)
        {
            holder.OnStimulusDelivered(new WorldStimulusDelivery(
                new CampaignContext(runner, dice, facts),
                stimulus.QualifiedId,
                rawAmount,
                effective,
                sourcePlace?.Key,
                nowMs));
        }

        if (runner.Rules.Domains.EventPoints.Contains(SystemicHooks.StimulusDelivered))
        {
            string targetToken = holder.DisplayToken
                ?? (holder.Place.Kind == EntityPlaceKind.Tile
                    ? $"tile:{holder.Place.X},{holder.Place.Y}"
                    : holder.Place.TargetId ?? holder.Name);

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

        // Phase 6: Independent boundary exposure (opt-in exposed worn items & exposed container contents),
        // starting each recipient from the incoming rawAmount rather than this holder's post-modifier effective.
        PropagateBoundaryExposure(runner, holder, stimulus, rawAmount, sourcePlace, nowMs, dice, index, facts, visitedPlaces, expandedContentsHolders);

        return effective;
    }

    private static void PropagateBoundaryExposure(
        CampaignRunner runner,
        ResolvedEntity holder,
        Definition stimulus,
        decimal rawAmount,
        EntityPlace? sourcePlace,
        long nowMs,
        DiceRoller dice,
        ConditionClockIndex index,
        List<PlayFact> facts,
        HashSet<string> visitedPlaces,
        HashSet<string>? expandedContentsHolders)
    {
        RuleSet rules = runner.Rules;

        // Opt-in worn equipment exposure when a stimulus reaches the wearer (skip if source was already one of this wearer's worn items).
        if (holder.Place.Kind == EntityPlaceKind.PartyMember
            && holder.Character is Character wearer
            && !(sourcePlace is { Kind: EntityPlaceKind.WornItem } wornSrc && wornSrc.CharacterId == holder.Place.CharacterId))
        {
            SlotPlacement?[] placements = EquipmentSlots.Place(rules, wearer.Equipment);
            List<EnumeratedItemCopy> wornItems = ItemPlaceResolver.EnumerateEquipment(rules, wearer).ToList();
            foreach (EnumeratedItemCopy worn in wornItems)
            {
                if (visitedPlaces.Contains(worn.Place.Key))
                {
                    continue;
                }

                Definition? actualSlot = worn.EquipmentIndex is int eqIdx && eqIdx >= 0 && eqIdx < placements.Length
                    ? placements[eqIdx]?.Slot
                    : null;
                bool defaultAllow = IsWornItemExposed(rules, worn.Copy.Item, actualSlot);
                if (AskTransmit(runner, dice, facts, stimulus, rawAmount, "worn", holder.Place.Key, holder.Kind, sourcePlace?.Key, worn.Place.Key, defaultAllow, nowMs))
                {
                    DeliverStimulusCore(runner, stimulus, rawAmount, worn.Place, sourcePlace, nowMs, dice, index, facts, applyCreatureTrackDamage: true, visitedPlaces, expandedContentsHolders);
                }
            }
        }

        // External stimulus entering a container with exposed_contents: true (or explicitly allowed by systemic.transmit).
        if ((expandedContentsHolders is null || !expandedContentsHolders.Contains(holder.Place.Key))
            && HasContainerChildren(holder)
            && (sourcePlace is null || !IsDescendantPlace(runner, sourcePlace.Key, holder.Place.Key)))
        {
            CampaignContext ctx = new(runner, dice, facts);
            bool defaultAllow = ContainerAllowsExternalContents(rules, holder, stimulus);
            List<string> children = rules.Domains.EnumerateTargetChildren(ctx, holder.Place.Key).ToList();
            foreach (string childKey in children)
            {
                if (visitedPlaces.Contains(childKey))
                {
                    continue;
                }

                if (AskTransmit(runner, dice, facts, stimulus, rawAmount, "contents", holder.Place.Key, holder.Kind, sourcePlace?.Key, childKey, defaultAllow, nowMs))
                {
                    EntityPlace childPlace = EntityPlace.TryParse(childKey, out EntityPlace? parsed) && parsed is not null
                        ? parsed
                        : EntityPlace.Custom(childKey);
                    DeliverStimulusCore(runner, stimulus, rawAmount, childPlace, sourcePlace ?? holder.Place, nowMs, dice, index, facts, applyCreatureTrackDamage: true, visitedPlaces, expandedContentsHolders);
                }
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="entry"/> has systemic clock behavior (unified game-time expiry, periodic emissions,
    /// declared <c>after_ms</c>/<c>after_seconds</c>/<c>after_minutes</c>, or an <c>on_expire</c> transition)
    /// owned exclusively by <see cref="AdvanceClock"/> rather than plain combatant timer expiry (#12015).
    /// </summary>
    public static bool IsSystemicTimed(ActiveCondition entry) =>
        entry.Expiry.Kind == ConditionExpiryKind.SystemicGameMs
        || entry.NextEmitGameMs is not null
        || entry.NextTurnMs is not null
        || SystemicDefinitions.EmitsOf(entry.Condition).Count > 0
        || SystemicDefinitions.OnExpireOf(entry.Condition) is not null
        || SystemicDefinitions.DefaultDurationMsOf(entry.Condition) is not null;

    /// <summary>Drains cross-area expiries and emissions due on the selected clock, ordered by time and place.</summary>
    public static void AdvanceClock(CampaignRunner runner, long nowMs, DiceRoller dice, ConditionClockIndex index, List<PlayFact> facts, ClockTimeBasis basis)
    {
        RuleSet rules = runner.Rules;
        KernelClock clock = runner.State.Clock;
        while (!runner.State.Ended)
        {
            if (!index.IsBuilt)
            {
                RebuildIndex(runner, index);
            }

            long nowSim = clock.PresentMs;
            long basisNow = basis == ClockTimeBasis.Calendar ? nowMs : nowSim;
            if (!index.TryPopDue(basis, basisNow, out long dueMs, out string? placeKey))
            {
                break;
            }

            long dueGame = basis == ClockTimeBasis.Calendar
                ? dueMs
                : runner.CalendarAtSimulation(dueMs);
            long dueSim = basis == ClockTimeBasis.Simulation
                ? dueMs
                : runner.SimulationAtCalendar(dueMs);
            ResolvedEntity? holder = Resolve(runner, placeKey!);
            if (holder is null)
            {
                continue;
            }

            EntityPlace place = holder.Place;
            bool creatureHolder = ConditionClockIndex.IsCreaturePlace(place.Key);
            bool transformed = false;
            List<(Definition Condition, ConditionEmitSpec Spec)> pendingEmits = [];
            if (creatureHolder && basis == ClockTimeBasis.Calendar)
            {
                // A turn that falls as the condition ends still counts, as the last turn of one does in a fight.
                RunTurnEffects(runner, holder, dueGame, index, dice, facts);
                if (runner.State.Ended)
                {
                    return;
                }
            }

            foreach (ActiveCondition entry in holder.Conditions.Entries.ToList())
            {
                if (creatureHolder && !IsSystemicTimed(entry))
                {
                    continue;
                }

                bool expired = entry.Expiry.Kind switch
                {
                    ConditionExpiryKind.GameMs => entry.Expiry.LongValue <= dueSim,
                    ConditionExpiryKind.SystemicGameMs => entry.TurnsLeft is null && entry.Expiry.LongValue <= dueGame,
                    _ => false,
                };
                bool emitDue = entry.NextEmitGameMs is long nextEmit && nextEmit <= dueGame;
                bool emissionBeforeExpiry = entry.NextEmitGameMs is long emitAt && (entry.Expiry.Kind == ConditionExpiryKind.GameMs
                    ? emitAt <= runner.CalendarInstantAtSimulation(entry.Expiry.LongValue)
                    : emitAt <= entry.Expiry.LongValue);

                if (emitDue && (!expired || emissionBeforeExpiry))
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
                    EmitCreatureConditionEndedFact(runner, holder, entry.Condition, dueSim, facts);
                    ConditionExpireSpec? onExpire = SystemicDefinitions.OnExpireOf(entry.Condition);
                    if (onExpire?.Text is not null)
                    {
                        facts.Add(new TextFact(onExpire.Text));
                    }

                    if (onExpire?.TransformTo is string trId && holder.TransformInto?.Invoke(trId) == true)
                    {
                        transformed = true;
                        facts.Add(new ConditionTransitionFact(place.Key, holder.Name, entry.Condition.QualifiedId, null, trId, "expired"));
                        break;
                    }

                    if (onExpire?.BecomesRef is string becomesRef
                        && rules.Find(DefinitionTypes.Condition, becomesRef, out _, entry.Condition.Module) is Definition nextCond)
                    {
                        long? durMs = SystemicDefinitions.DefaultDurationMsOf(nextCond);
                        ConditionExpiry nextExp = durMs is long d ? ConditionExpiry.SystemicGameMs(checked(dueGame + d)) : ConditionExpiry.Permanent;
                        long? nextIv = SystemicDefinitions.EmitIntervalMsOf(nextCond);
                        long? nextEm = nextIv is long ivMs && ivMs > 0 && SystemicDefinitions.EmitsOf(nextCond).Count > 0 ? checked(dueGame + ivMs) : null;
                        holder.Conditions.Apply(nextCond, nextExp, null, nextEm, replaceExpiry: true);
                        facts.Add(new ConditionTransitionFact(place.Key, holder.Name, entry.Condition.QualifiedId, nextCond.QualifiedId, null, "expired"));
                    }
                    else
                    {
                        facts.Add(new ConditionTransitionFact(place.Key, holder.Name, entry.Condition.QualifiedId, null, null, "expired"));
                    }
                }
            }

            if (!transformed)
            {
                holder.CommitConditions?.Invoke(holder.Conditions);
                Reindex(runner, index, holder);
            }

            // Deliver due emissions to resolved scopes (self-excluded & deduplicated; guard scoped to emitter's area, #12014).
            Definition? emitterArea = ResolveScopeArea(runner, holder);
            foreach ((Definition emitCond, ConditionEmitSpec emit) in pendingEmits)
            {
                if (emit.WhenPath is string whenPath && !runner.IsTrue(emitCond, whenPath, emitterArea))
                {
                    continue;
                }

                if (rules.Find(SystemicDefinitions.Stimulus, emit.StimulusRef, out _, emitCond.Module) is not Definition stim)
                {
                    continue;
                }

                HashSet<string> expandedContentsHolders = new(StringComparer.Ordinal);
                List<EntityPlace> targets = ResolveEmissionTargets(runner, holder, emit.Scope, emit.Respect, stim, emit.Amount, dueGame, dice, facts, expandedContentsHolders, emit.Radius);
                HashSet<string> pulseVisited = new(StringComparer.Ordinal);
                Dictionary<string, (string? AreaId, int? X, int? Y, double? WorldX, double? WorldY, double? WorldZ)> beforeTargetPose = new(StringComparer.Ordinal);
                if (targets.Count > 1)
                {
                    foreach (EntityPlace t in targets)
                    {
                        if (Resolve(runner, t.Key, allowDice: false) is ResolvedEntity pre)
                        {
                            beforeTargetPose[t.Key] = (pre.AreaId, pre.X, pre.Y, pre.WorldX, pre.WorldY, pre.WorldZ);
                        }
                    }
                }

                foreach (EntityPlace target in targets)
                {
                    if (runner.State.Ended)
                    {
                        break;
                    }

                    // Preserve the pulse's spatial scope per recipient: skip a remaining target only if it
                    // left emitterArea or was itself relocated (e.g. via respawn/teleport), while keeping
                    // unmoved in-range companions eligible after pointman succession (#12012).
                    if (targets.Count > 1)
                    {
                        ResolvedEntity? currentTarget = Resolve(runner, target.Key, allowDice: false);
                        if (currentTarget is null)
                        {
                            continue;
                        }

                        if (emitterArea is not null
                            && currentTarget.AreaId is string currentAreaId
                            && !string.Equals(currentAreaId, emitterArea.QualifiedId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (beforeTargetPose.TryGetValue(target.Key, out var prior))
                        {
                            if (!string.Equals(currentTarget.AreaId, prior.AreaId, StringComparison.Ordinal))
                            {
                                continue;
                            }

                            if (currentTarget.WorldX is double cwx && currentTarget.WorldY is double cwy && currentTarget.WorldZ is double cwz
                                && prior.WorldX is double pwx && prior.WorldY is double pwy && prior.WorldZ is double pwz)
                            {
                                double ddx = cwx - pwx;
                                double ddy = cwy - pwy;
                                double ddz = cwz - pwz;
                                if ((ddx * ddx) + (ddy * ddy) + (ddz * ddz) > 0.0025)
                                {
                                    continue;
                                }
                            }
                            else if (currentTarget.X != prior.X || currentTarget.Y != prior.Y)
                            {
                                continue;
                            }
                        }
                    }

                    DeliverStimulusCore(runner, stim, emit.Amount, target, place, dueGame, dice, index, facts, applyCreatureTrackDamage: true, pulseVisited, expandedContentsHolders);
                }
            }
        }
    }

    private static void EmitCreatureConditionEndedFact(
        CampaignRunner runner,
        ResolvedEntity holder,
        Definition condition,
        long atMs,
        List<PlayFact> facts)
    {
        if (holder.Place.Kind == EntityPlaceKind.PartyMember
            && holder.Character is Character character
            && runner.State.Party.IndexOf(character) is int memberIndex
            && memberIndex >= 0
            && memberIndex < runner.State.Party.Count)
        {
            facts.Add(new SceneConditionFact(memberIndex + 1, runner.State.Party[memberIndex].Name, condition.Name, false));
        }
        else if (holder.Character is Character other)
        {
            runner.Fights.ConditionEnded(other, condition);
        }
        else if (holder.Kind == "bodymember"
            && Tactics.TacticsTargetProvider.TryParseMemberPlace(holder.Place.Key, out string areaId, out string bodyId, out string memberId))
        {
            string bodyName = Tactics.TacticsArea.Find(runner.Rules, areaId)?.Placement(bodyId)?.Name ?? bodyId;
            facts.Add(new Tactics.MemberConditionEndedFact(areaId, bodyId, bodyName, memberId, holder.Name, condition.Name, atMs));
        }
    }

    /// <summary>Resolves all target places in <paramref name="scope"/> relative to <paramref name="source"/> through the registered <see cref="IWorldTargetProvider"/>s, excluding self and deduplicating by canonical place key.</summary>
    public static List<EntityPlace> ResolveEmissionTargets(
        CampaignRunner runner,
        ResolvedEntity source,
        string scope,
        string? respect = null,
        Definition? stimulus = null,
        decimal amount = 0m,
        long nowMs = 0,
        DiceRoller? dice = null,
        List<PlayFact>? facts = null,
        HashSet<string>? expandedContentsHolders = null,
        double? radius = null,
        bool allowDice = true)
    {
        HashSet<string> seen = new(StringComparer.Ordinal) { source.Place.Key };
        List<EntityPlace> targets = [];
        DiceRoller? effectiveDice = dice ?? (allowDice ? new DiceRoller(Kernel.Random.DeterministicRandom.Shared, runner.State.Seed, "target.emit") : null);
        List<PlayFact> effectiveFacts = facts ?? [];
        CampaignContext ctx = new(runner, effectiveDice, effectiveFacts);

        void AddKey(string placeKey)
        {
            if (seen.Add(placeKey))
            {
                EntityPlace ep = EntityPlace.TryParse(placeKey, out EntityPlace? parsed) && parsed is not null
                    ? parsed
                    : EntityPlace.Custom(placeKey);
                targets.Add(ep);
            }
        }

        string[] scopes = scope == "touching"
            ? ["contents", "container", "holder", "cell"]
            : [scope];

        IReadOnlyList<WorldTarget>? cachedSpatial = null;
        string? cachedSpatialArea = null;
        IReadOnlyList<WorldTarget> SpatialIn(string areaId)
        {
            if (cachedSpatial is not null && string.Equals(cachedSpatialArea, areaId, StringComparison.Ordinal))
            {
                return cachedSpatial;
            }

            cachedSpatialArea = areaId;
            cachedSpatial = runner.Rules.Domains.EnumerateSpatialTargets(ctx, areaId);
            return cachedSpatial;
        }

        void CollectCell(string areaId, int x, int y)
        {
            if (runner.Rules.Find(DefinitionTypes.Area, areaId, out _) is not Definition area)
            {
                return;
            }

            (_, _, bool inBounds) = ReadTileInfo(runner.Rules, area, x, y);
            if (!inBounds)
            {
                return;
            }

            AddKey(EntityPlace.Tile(areaId, x, y).Key);
            foreach (WorldTarget candidate in SpatialIn(areaId))
            {
                if (candidate.ReceiveSpatialStimulus
                    && candidate.Position is WorldPoint pt
                    && (int)Math.Floor(pt.X) == x
                    && (int)Math.Floor(pt.Y) == y)
                {
                    AddKey(candidate.Place);
                }
            }
        }

        bool CanCrossEnclosingContainers(string? stopBeforePlace = null)
        {
            if (stimulus is null)
            {
                return true;
            }

            string? cur = source.Place.Key;
            for (int depth = 0; depth < 32 && cur is not null; depth++)
            {
                string? parent = runner.Rules.Domains.ParentOfTarget(ctx, cur);
                if (parent is null || string.Equals(parent, stopBeforePlace, StringComparison.Ordinal))
                {
                    break;
                }

                if (Resolve(runner, parent) is ResolvedEntity parentHolder
                    && (parentHolder.ItemCopy is not null || parentHolder.Place.Kind == EntityPlaceKind.AreaObject))
                {
                    bool defaultAllow = ContainerAllowsBoundary(runner.Rules, parentHolder, stimulus);
                    if (!AskTransmit(runner, effectiveDice, effectiveFacts, stimulus, amount, "container", parent, parentHolder.Kind, source.Place.Key, parent, defaultAllow, nowMs))
                    {
                        return false;
                    }
                }

                cur = parent;
            }

            return true;
        }

        foreach (string s in scopes)
        {
            switch (s)
            {
                case "contents":
                {
                    if (stimulus is null)
                    {
                        // Non-stimulus interaction operations (e.g. apply_condition / set_state to "contents")
                        // preserve direct-child selection rather than recursing through nested bags.
                        foreach (string child in runner.Rules.Domains.EnumerateTargetChildren(ctx, source.Place.Key))
                        {
                            AddKey(child);
                        }

                        break;
                    }

                    Queue<ResolvedEntity> pending = new();
                    pending.Enqueue(source);
                    HashSet<string> expanded = new(StringComparer.Ordinal) { source.Place.Key };
                    while (pending.Count > 0)
                    {
                        ResolvedEntity cur = pending.Dequeue();
                        expandedContentsHolders?.Add(cur.Place.Key);
                        bool defaultAllow = ContainerAllowsBoundary(runner.Rules, cur, stimulus);
                        foreach (string child in runner.Rules.Domains.EnumerateTargetChildren(ctx, cur.Place.Key))
                        {
                            if (!AskTransmit(runner, effectiveDice, effectiveFacts, stimulus, amount, "contents", cur.Place.Key, cur.Kind, source.Place.Key, child, defaultAllow, nowMs))
                            {
                                continue;
                            }

                            AddKey(child);
                            if (expanded.Add(child) && Resolve(runner, child) is ResolvedEntity childHolder && HasContainerChildren(childHolder))
                            {
                                pending.Enqueue(childHolder);
                            }
                        }
                    }

                    break;
                }

                case "container":
                    if (runner.Rules.Domains.ParentOfTarget(ctx, source.Place.Key) is string parentKey)
                    {
                        if (stimulus is not null && Resolve(runner, parentKey) is ResolvedEntity parentHolder)
                        {
                            bool defaultAllow = ContainerAllowsBoundary(runner.Rules, parentHolder, stimulus);
                            if (!AskTransmit(runner, effectiveDice, effectiveFacts, stimulus, amount, "container", parentKey, parentHolder.Kind, source.Place.Key, parentKey, defaultAllow, nowMs))
                            {
                                break;
                            }
                        }

                        AddKey(parentKey);
                    }

                    break;

                case "holder":
                    if (runner.Rules.Domains.HolderOfTarget(ctx, source.Place.Key) is string holderKey)
                    {
                        if (!CanCrossEnclosingContainers(stopBeforePlace: holderKey))
                        {
                            break;
                        }

                        if (stimulus is not null && Resolve(runner, holderKey) is ResolvedEntity outerHolder)
                        {
                            bool defaultAllow = outerHolder.Place.Kind == EntityPlaceKind.AreaObject
                                ? ContainerAllowsBoundary(runner.Rules, outerHolder, stimulus)
                                : true;
                            if (!AskTransmit(runner, effectiveDice, effectiveFacts, stimulus, amount, "holder", holderKey, outerHolder.Kind, source.Place.Key, holderKey, defaultAllow, nowMs))
                            {
                                break;
                            }
                        }

                        AddKey(holderKey);
                    }

                    break;

                case "cell":
                    if (source.AreaId is string cArea && CanCrossEnclosingContainers())
                    {
                        if (runner.Rules.Find(DefinitionTypes.Area, cArea, out _) is Definition cAreaDef
                            && ContinuousAreaConfig.IsContinuous(cAreaDef))
                        {
                            CollectContinuous(cAreaDef, radius ?? 1.0, respect, includeCellTile: true);
                        }
                        else if (source.X is int cx && source.Y is int cy)
                        {
                            CollectCell(cArea, cx, cy);
                        }
                    }

                    break;

                case "adjacent":
                    if (source.AreaId is string aArea && CanCrossEnclosingContainers())
                    {
                        Definition? areaDef = runner.Rules.Find(DefinitionTypes.Area, aArea, out _);
                        if (areaDef is not null && ContinuousAreaConfig.IsContinuous(areaDef))
                        {
                            CollectContinuous(areaDef, radius ?? 1.35, respect, includeCellTile: false);
                        }
                        else if (source.X is int ax && source.Y is int ay)
                        {
                            foreach ((int dx, int dy, Facing dir) in new[] { (0, -1, Facing.North), (1, 0, Facing.East), (0, 1, Facing.South), (-1, 0, Facing.West) })
                            {
                                int nx = ax + dx;
                                int ny = ay + dy;
                                if (respect is not null && areaDef is not null && !CanTraverseAdjacent(runner, areaDef, ax, ay, dir, nx, ny, respect))
                                {
                                    continue;
                                }

                                CollectCell(aArea, nx, ny);
                            }
                        }
                    }

                    break;
            }
        }

        void CollectContinuous(Definition area, double effectiveRadius, string? barrierRule, bool includeCellTile)
        {
            WorldTarget? sourceTarget = runner.Rules.Domains.ResolveTarget(ctx, source.Place.Key);
            SpatialVec3 origin = ContinuousSpatialTargeting.SourceOriginOf(runner, area, source, sourceTarget);

            if (includeCellTile
                && (area.Json.TryGetProperty("tilemap", out _) || area.Json.TryGetProperty("map", out _)))
            {
                int tileX = (int)Math.Floor(origin.X);
                int tileY = (int)Math.Floor(origin.Y);
                (_, _, bool inBounds) = ReadTileInfo(runner.Rules, area, tileX, tileY);
                if (inBounds)
                {
                    AddKey(EntityPlace.Tile(area.QualifiedId, tileX, tileY).Key);
                }
            }

            foreach (WorldTarget candidate in SpatialIn(area.QualifiedId))
            {
                if (!candidate.ReceiveSpatialStimulus || candidate.Position is null)
                {
                    continue;
                }

                double dist = ContinuousSpatialTargeting.DistanceToTarget(origin, candidate);
                if (dist > effectiveRadius + 1e-6)
                {
                    continue;
                }

                if (!ContinuousSpatialTargeting.HasPropagationPath(runner, area, origin, candidate, barrierRule))
                {
                    continue;
                }

                AddKey(candidate.Place);
            }
        }

        return targets;
    }

    /// <summary>
    /// Campaign time in whole milliseconds, which systemic conditions are timed by. The simulation clock
    /// (<c>Clock.ElapsedMs</c>) runs at another speed when the calendar has a <c>time_scale</c>, so the two don't mix.
    /// </summary>
    public static long CurrentGameMs(CampaignRunner runner) => runner.State.Time.GameMs;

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

    /// <summary>
    /// Reads an area object's state without mutating <see cref="CampaignState"/> (never inserts into
    /// <c>state.Features.ObjectStates</c> and never suppresses later <see cref="InitializeAreaConditions"/>).
    /// When the object has not yet been visited, builds a transient in-memory view populated with authored
    /// <c>items</c> and authored starting <c>conditions</c> for accurate dry-run inspection.
    /// </summary>
    internal static WorldObjectState PeekObjectState(CampaignState state, Definition area, string objectId, JsonElement objJson, RuleSet rules)
    {
        string key = ObjectKey(area.QualifiedId, objectId);
        if (state.Features.ObjectStates.TryGetValue(key, out WorldObjectState? existing))
        {
            if (existing.Contents is not null
                || !objJson.TryGetProperty("items", out JsonElement existingItemsEl)
                || existingItemsEl.ValueKind != JsonValueKind.Array)
            {
                return existing;
            }

            WorldObjectState view = new()
            {
                Removed = existing.Removed,
                Lit = existing.Lit,
                X = existing.X,
                Y = existing.Y,
                TransformedTo = existing.TransformedTo,
                Contents = ReadInitialObjectItems(area, existingItemsEl, rules),
            };
            foreach (KeyValuePair<string, string> kv in existing.Values)
            {
                view.Values[kv.Key] = kv.Value;
            }

            foreach (ActiveCondition entry in existing.ActiveConditions.Entries)
            {
                view.ActiveConditions.Apply(entry.Condition, entry.Expiry, entry.Values, entry.NextEmitGameMs, replaceExpiry: true);
            }

            return view;
        }

        WorldObjectState transient = new();
        if (objJson.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            transient.Contents = ReadInitialObjectItems(area, itemsEl, rules);
        }

        if (objJson.TryGetProperty("conditions", out JsonElement condsEl) && condsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement cEl in condsEl.EnumerateArray())
            {
                if (cEl.ValueKind == JsonValueKind.String
                    && rules.Find(DefinitionTypes.Condition, cEl.GetString()!, out _, area.Module) is Definition cond)
                {
                    transient.ActiveConditions.Apply(cond, ConditionExpiry.Permanent);
                }
            }
        }

        return transient;
    }

    private static List<ItemCopy> ReadInitialObjectItems(Definition area, JsonElement itemsEl, RuleSet rules)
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

        return initial;
    }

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

    internal static void SyncConditionLighting(WorldObjectState objState)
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

    /// <summary>Resolves the area definition owning <paramref name="holder"/> without mutating campaign state, or null for non-spatial holders (#12014).</summary>
    public static Definition? ResolveScopeArea(CampaignRunner runner, ResolvedEntity? holder)
    {
        string? areaId = holder?.AreaId ?? holder?.Place.AreaId;
        if (string.IsNullOrWhiteSpace(areaId))
        {
            return null;
        }

        return runner.Rules.Find(DefinitionTypes.Area, areaId, out _);
    }

    private static List<(Definition Material, MaterialCatchSpec Catch)> SelectBestMaterialCatches(
        CampaignRunner runner,
        List<Definition> materials,
        Definition stimulus,
        decimal effective,
        Definition? scopeArea = null)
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

                if (caught.WhenPath is string whenPath && !runner.IsTrue(mat, whenPath, scopeArea))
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

    internal static (string Name, HashSet<string> Tags, bool InBounds) ReadTileInfo(RuleSet rules, Definition area, int x, int y)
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

    internal static bool TryFindAreaObject(Definition area, string objectId, out JsonElement objJson)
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

    internal static bool TryFindAreaActor(Definition area, string actorId, out JsonElement actorJson)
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

    internal static HashSet<string> CollectCreatureTags(Creature creature)
    {
        HashSet<string> tags = new(creature.Tags, StringComparer.OrdinalIgnoreCase);

        static void AddDefinitionTags(HashSet<string> dst, Definition? def)
        {
            if (def is null)
            {
                return;
            }

            foreach (string tag in SystemicDefinitions.ReadTags(def.Json))
            {
                dst.Add(tag);
            }
        }

        AddDefinitionTags(tags, creature.Monster);
        AddDefinitionTags(tags, creature.Race);
        foreach (Definition characterClass in creature.ClassLevels.Keys)
        {
            AddDefinitionTags(tags, characterClass);
        }

        foreach (Definition feature in creature.Features)
        {
            AddDefinitionTags(tags, feature);
        }

        foreach (Definition condition in creature.Conditions)
        {
            AddDefinitionTags(tags, condition);
        }

        // Equipped items do NOT leak their own `tags` (for example `torch_fuel`) onto the wearer;
        // only explicit `wearer_tags` (for example `smoke_filter` on a damp cloak) grant tags while equipped.
        foreach (ItemCopy copy in creature.Equipment.Copies)
        {
            if (copy.Item.Json.TryGetProperty("wearer_tags", out JsonElement wt) && wt.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in wt.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
                    {
                        tags.Add(entry.GetString()!.Trim());
                    }
                }
            }
        }

        return tags;
    }

    internal static bool IsWornItemExposed(RuleSet rules, Definition item, Definition? actualSlot = null)
    {
        if (item.Json.TryGetProperty("exposed", out JsonElement exposedEl) && exposedEl.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (item.Json.TryGetProperty("exposed", out JsonElement exposedFalse) && exposedFalse.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        if (actualSlot is not null)
        {
            return actualSlot.Json.TryGetProperty("exposed", out JsonElement actualExp)
                && actualExp.ValueKind == JsonValueKind.True;
        }

        string slotId = SlotOfItem(rules, item);
        foreach (Definition slot in rules.OfType(DefinitionTypes.Slot))
        {
            if (string.Equals(slot.Id, slotId, StringComparison.OrdinalIgnoreCase)
                && slot.Json.TryGetProperty("exposed", out JsonElement slotExp)
                && slotExp.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasContainerChildren(ResolvedEntity holder) =>
        (holder.ItemCopy is ItemCopy { Contents.Count: > 0 })
        || (holder.Place.Kind == EntityPlaceKind.AreaObject && holder.ObjectState?.Contents is { Count: > 0 });

    private static bool IsDescendantPlace(CampaignRunner runner, string candidatePlace, string ancestorPlace)
    {
        if (string.Equals(candidatePlace, ancestorPlace, StringComparison.Ordinal))
        {
            return true;
        }

        CampaignContext ctx = new(runner, new DiceRoller(Kernel.Random.DeterministicRandom.Shared, runner.State.Seed, "target.anc"), []);
        string? cur = candidatePlace;
        for (int depth = 0; depth < 32 && cur is not null; depth++)
        {
            cur = runner.Rules.Domains.ParentOfTarget(ctx, cur);
            if (string.Equals(cur, ancestorPlace, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetContainerJson(RuleSet rules, ResolvedEntity holder, out JsonElement containerJson, out string? ownerModule)
    {
        if (holder.ItemCopy is ItemCopy copy
            && copy.Item.Json.TryGetProperty("container", out JsonElement itemCont)
            && itemCont.ValueKind == JsonValueKind.Object)
        {
            containerJson = itemCont;
            ownerModule = copy.Item.Module;
            return true;
        }

        if (holder.Place.Kind == EntityPlaceKind.AreaObject
            && holder.Place.AreaId is string areaId
            && holder.Place.TargetId is string objId
            && rules.Find(DefinitionTypes.Area, areaId, out _) is Definition area
            && TryFindAreaObject(area, objId, out JsonElement objJson)
            && objJson.TryGetProperty("container", out JsonElement objCont)
            && objCont.ValueKind == JsonValueKind.Object)
        {
            containerJson = objCont;
            ownerModule = area.Module;
            return true;
        }

        containerJson = default;
        ownerModule = null;
        return false;
    }

    private static bool IsContainerSealed(ResolvedEntity holder, JsonElement containerJson)
    {
        if (holder.ItemCopy is ItemCopy copy)
        {
            if (copy.State.TryGetValue("sealed", out Kernel.Expressions.Value itemSealed)
                && itemSealed.Type == Kernel.Expressions.ExprType.Boolean)
            {
                return itemSealed.Boolean;
            }

            return containerJson.TryGetProperty("sealed", out JsonElement itemSealedDefault) && itemSealedDefault.ValueKind == JsonValueKind.True;
        }

        if (holder.ObjectState is WorldObjectState objState
            && objState.Values.TryGetValue("sealed", out string? objSealed)
            && bool.TryParse(objSealed, out bool parsedSealed))
        {
            return parsedSealed;
        }

        return containerJson.TryGetProperty("sealed", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.True;
    }

    private static bool MatchesStimulusRefList(RuleSet rules, JsonElement containerJson, string property, string? ownerModule, Definition stimulus)
    {
        if (!containerJson.TryGetProperty(property, out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement entry in listEl.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(entry.GetString()))
            {
                continue;
            }

            string raw = entry.GetString()!;
            if (rules.Find(SystemicDefinitions.Stimulus, raw, out _, ownerModule) is Definition resolved && resolved == stimulus)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ContainerAllowsBoundary(RuleSet rules, ResolvedEntity holder, Definition stimulus)
    {
        if (!TryGetContainerJson(rules, holder, out JsonElement containerJson, out string? ownerModule))
        {
            return true;
        }

        if (MatchesStimulusRefList(rules, containerJson, "blocks_stimuli", ownerModule, stimulus))
        {
            return false;
        }

        bool hasTransmits = containerJson.TryGetProperty("transmits", out JsonElement trEl)
            && trEl.ValueKind == JsonValueKind.Array
            && trEl.GetArrayLength() > 0;
        if (hasTransmits)
        {
            return MatchesStimulusRefList(rules, containerJson, "transmits", ownerModule, stimulus);
        }

        return !IsContainerSealed(holder, containerJson);
    }

    internal static bool ContainerAllowsExternalContents(RuleSet rules, ResolvedEntity holder, Definition stimulus)
    {
        if (!TryGetContainerJson(rules, holder, out JsonElement containerJson, out _))
        {
            return false;
        }

        if (!containerJson.TryGetProperty("exposed_contents", out JsonElement expEl) || expEl.ValueKind != JsonValueKind.True)
        {
            return false;
        }

        return ContainerAllowsBoundary(rules, holder, stimulus);
    }

    private static bool AskTransmit(
        CampaignRunner runner,
        DiceRoller? dice,
        List<PlayFact> facts,
        Definition stimulus,
        decimal rawAmount,
        string direction,
        string boundaryPlace,
        string boundaryKind,
        string? sourcePlace,
        string targetPlace,
        bool defaultAllow,
        long nowMs)
    {
        if (!runner.Rules.Domains.HookPoints.Contains(SystemicHooks.SystemicTransmit))
        {
            return defaultAllow;
        }

        SystemicTransmitAnswer? answer = runner.Rules.Domains.Ask(
            SystemicHooks.SystemicTransmit,
            new CampaignContext(runner, dice, facts),
            new SystemicTransmitQuery(
                stimulus.QualifiedId,
                rawAmount,
                direction,
                boundaryPlace,
                boundaryKind,
                sourcePlace,
                targetPlace,
                defaultAllow,
                nowMs));
        return answer?.Allow ?? defaultAllow;
    }

    internal static int FindWornEquipIndex(RuleSet rules, Character member, string slotId, int slotPosition)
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

    internal static ItemCopy? FollowContainerPath(ItemCopy root, IReadOnlyList<int> path)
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

    internal static ItemCopy ReplaceAtContainerPath(ItemCopy root, IReadOnlyList<int> path, Func<ItemCopy, ItemCopy> transform)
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

    internal static bool WriteFloorCopy(CampaignState state, EntityPlace place, Func<ItemCopy, ItemCopy> updateLeaf)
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

    internal static EntityPlace ChildItemPlace(EntityPlace parent, int childSlot)
    {
        int[] nextPath = [.. parent.ContainerPath, childSlot];
        return parent.Kind switch
        {
            EntityPlaceKind.WornItem => EntityPlace.WornItem(parent.CharacterId!, parent.Slot!, parent.SlotPosition, nextPath),
            EntityPlaceKind.PackItem when parent.IsStash => EntityPlace.StashItem(parent.PartyId!, parent.Index, nextPath),
            EntityPlaceKind.PackItem => EntityPlace.PackItem(parent.CharacterId!, parent.Index, nextPath),
            EntityPlaceKind.VaultItem => EntityPlace.VaultItem(parent.Index, nextPath),
            EntityPlaceKind.ObjectItem => EntityPlace.ObjectItem(parent.AreaId!, parent.TargetId!, parent.Index, nextPath),
            EntityPlaceKind.ActorItem => EntityPlace.ActorItem(parent.AreaId!, parent.TargetId!, parent.Index, nextPath),
            EntityPlaceKind.FloorItem => EntityPlace.FloorItem(parent.AreaId!, parent.X, parent.Y, parent.Index, nextPath),
            EntityPlaceKind.DroppedPickup => EntityPlace.DroppedPickup(parent.AreaId!, parent.TargetId!, nextPath),
            EntityPlaceKind.CorpseItem => EntityPlace.CorpseItem(parent.AreaId!, parent.TargetId!, parent.Index, nextPath),
            _ => parent,
        };
    }

    internal static EntityPlace? ParentContainerPlace(EntityPlace child)
    {
        if (child.ContainerPath.Count > 0)
        {
            int[] parentPath = child.ContainerPath.Take(child.ContainerPath.Count - 1).ToArray();
            return child.Kind switch
            {
                EntityPlaceKind.WornItem => EntityPlace.WornItem(child.CharacterId!, child.Slot!, child.SlotPosition, parentPath),
                EntityPlaceKind.PackItem when child.IsStash => EntityPlace.StashItem(child.PartyId!, child.Index, parentPath),
                EntityPlaceKind.PackItem => EntityPlace.PackItem(child.CharacterId!, child.Index, parentPath),
                EntityPlaceKind.VaultItem => EntityPlace.VaultItem(child.Index, parentPath),
                EntityPlaceKind.ObjectItem => EntityPlace.ObjectItem(child.AreaId!, child.TargetId!, child.Index, parentPath),
                EntityPlaceKind.ActorItem => EntityPlace.ActorItem(child.AreaId!, child.TargetId!, child.Index, parentPath),
                EntityPlaceKind.FloorItem => EntityPlace.FloorItem(child.AreaId!, child.X, child.Y, child.Index, parentPath),
                EntityPlaceKind.DroppedPickup => EntityPlace.DroppedPickup(child.AreaId!, child.TargetId!, parentPath),
                EntityPlaceKind.CorpseItem => EntityPlace.CorpseItem(child.AreaId!, child.TargetId!, child.Index, parentPath),
                _ => null,
            };
        }

        return child.Kind switch
        {
            EntityPlaceKind.ObjectItem => EntityPlace.AreaObject(child.AreaId!, child.TargetId!),
            EntityPlaceKind.ActorItem => EntityPlace.AreaActor(child.AreaId!, child.TargetId!),
            EntityPlaceKind.CorpseItem => EntityPlace.Custom($"corpse:{child.AreaId}@{child.TargetId}", areaId: child.AreaId, targetId: child.TargetId),
            EntityPlaceKind.WornItem or EntityPlaceKind.PackItem when child.CharacterId is string id => EntityPlace.PartyMember(id),
            _ => null,
        };
    }

    internal static bool TrySplitObjectKey(string key, out string areaId, out string targetId)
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

    internal static bool TrySplitTileKey(string key, out string areaId, out int x, out int y)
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

    /// <summary>Dry-run transmission decision for a container or worn boundary evaluated during <c>tales interact explain</c>.</summary>
    public sealed record ExplainTransmissionDecision(
        string Direction,
        string BoundaryPlace,
        string TargetPlace,
        bool Allowed,
        string Status,
        string Reason);

    /// <summary>Dry-run material &amp; condition reaction preview returned by <c>tales interact explain</c> (zero state mutation, zero RNG draws).</summary>
    public sealed record ExplainMaterialOutcome(
        string StimulusId,
        decimal RawAmount,
        decimal EffectiveAmount,
        IReadOnlyList<string> Materials,
        IReadOnlyList<string> AppliedConditions,
        IReadOnlyList<string> RemovedConditions,
        string? TransformTo,
        IReadOnlyList<string> Effects,
        IReadOnlyList<ExplainTransmissionDecision> Transmissions);

    /// <summary>
    /// Evaluates the enclosing container transmission chain (if any) for <paramref name="targetPlace"/>
    /// without mutating game state or drawing RNG. Returns the overall status (<c>"direct"</c>,
    /// <c>"transmitted"</c>, <c>"sealed"</c>, <c>"blocked"</c>, or <c>"hook_denied"</c>) and detailed boundary hops.
    /// </summary>
    internal static (string Status, string? Detail, List<ExplainTransmissionDecision> Decisions) InspectEnclosingTransmission(
        CampaignRunner runner,
        EntityPlace targetPlace,
        Definition? stimulus,
        decimal rawAmount)
    {
        List<ExplainTransmissionDecision> decisions = [];
        RuleSet rules = runner.Rules;
        CampaignContext readCtx = new(runner, null, []);
        long nowMs = CurrentGameMs(runner);

        string cur = targetPlace.Key;
        string overallStatus = "direct";
        string? detail = null;

        for (int depth = 0; depth < 8; depth++)
        {
            string? parentKey = rules.Domains.ParentOfTarget(readCtx, cur);
            if (string.IsNullOrWhiteSpace(parentKey) || string.Equals(parentKey, cur, StringComparison.Ordinal))
            {
                break;
            }

            ResolvedEntity? parentHolder = Resolve(runner, parentKey, allowDice: false);
            if (parentHolder is not null && TryGetContainerJson(rules, parentHolder, out JsonElement containerJson, out string? ownerModule))
            {
                (bool allowed, string hopStatus, string hopReason) = EvaluateContainerTransmissionDryRun(
                    runner,
                    readCtx,
                    parentHolder,
                    containerJson,
                    ownerModule,
                    stimulus,
                    rawAmount,
                    sourcePlaceKey: null,
                    targetPlaceKey: cur,
                    useBoundaryPolicy: false,
                    nowMs);

                decisions.Add(new ExplainTransmissionDecision("contents", parentKey, cur, allowed, hopStatus, hopReason));
                if (!allowed)
                {
                    overallStatus = hopStatus;
                    detail = hopReason;
                    break;
                }

                overallStatus = "transmitted";
            }

            cur = parentKey;
        }

        return (overallStatus, detail, decisions);
    }

    /// <summary>
    /// Dry-run mirror of <c>ResolveEmissionTargets(..., "contents", ...)</c>: evaluates container boundary rules and
    /// <c>systemic.transmit</c> hooks (passing <paramref name="container"/>'s canonical place as <c>source</c>, matching runtime)
    /// without mutating state or drawing RNG.
    /// </summary>
    internal static (string Status, string? Detail, List<EntityPlace> AllowedRecipients, List<ExplainTransmissionDecision> Decisions, HashSet<string> ExpandedHolders) InspectContentsTransmission(
        CampaignRunner runner,
        ResolvedEntity container,
        Definition stimulus,
        decimal rawAmount)
    {
        List<EntityPlace> allowedRecipients = [];
        List<ExplainTransmissionDecision> decisions = [];
        HashSet<string> expandedHolders = new(StringComparer.Ordinal);
        RuleSet rules = runner.Rules;
        CampaignContext readCtx = new(runner, null, []);
        long nowMs = CurrentGameMs(runner);

        string overallStatus = "direct";
        string? firstDeniedStatus = null;
        string? firstDeniedDetail = null;

        Queue<ResolvedEntity> pending = new();
        pending.Enqueue(container);
        HashSet<string> expanded = new(StringComparer.Ordinal) { container.Place.Key };
        HashSet<string> seen = new(StringComparer.Ordinal);
        bool sawAnyChild = false;

        while (pending.Count > 0)
        {
            ResolvedEntity cur = pending.Dequeue();
            expandedHolders.Add(cur.Place.Key);
            bool hasContainerMeta = TryGetContainerJson(rules, cur, out JsonElement containerJson, out string? ownerModule);
            foreach (string childKey in rules.Domains.EnumerateTargetChildren(readCtx, cur.Place.Key))
            {
                sawAnyChild = true;
                (bool allowed, string hopStatus, string hopReason) = hasContainerMeta
                    ? EvaluateContainerTransmissionDryRun(
                        runner,
                        readCtx,
                        cur,
                        containerJson,
                        ownerModule,
                        stimulus,
                        rawAmount,
                        sourcePlaceKey: container.Place.Key,
                        targetPlaceKey: childKey,
                        useBoundaryPolicy: true,
                        nowMs)
                    : EvaluateProviderBoundaryTransmissionDryRun(
                        runner,
                        readCtx,
                        cur,
                        stimulus,
                        rawAmount,
                        sourcePlaceKey: container.Place.Key,
                        targetPlaceKey: childKey,
                        nowMs);

                decisions.Add(new ExplainTransmissionDecision("contents", cur.Place.Key, childKey, allowed, hopStatus, hopReason));
                if (!allowed)
                {
                    firstDeniedStatus ??= hopStatus;
                    firstDeniedDetail ??= hopReason;
                    continue;
                }

                if (seen.Add(childKey))
                {
                    EntityPlace childPlace = EntityPlace.TryParse(childKey, out EntityPlace? parsed) && parsed is not null
                        ? parsed
                        : EntityPlace.Custom(childKey);
                    allowedRecipients.Add(childPlace);
                }

                if (expanded.Add(childKey)
                    && Resolve(runner, childKey, allowDice: false) is ResolvedEntity childHolder
                    && HasContainerChildren(childHolder))
                {
                    pending.Enqueue(childHolder);
                }
            }
        }

        if (allowedRecipients.Count > 0)
        {
            overallStatus = "transmitted";
        }
        else if (firstDeniedStatus is not null)
        {
            overallStatus = firstDeniedStatus;
        }
        else if (!sawAnyChild && TryGetContainerJson(rules, container, out JsonElement emptyJson, out string? emptyMod))
        {
            (bool allowed, string hopStatus, string hopReason) = EvaluateContainerTransmissionDryRun(
                runner,
                readCtx,
                container,
                emptyJson,
                emptyMod,
                stimulus,
                rawAmount,
                sourcePlaceKey: container.Place.Key,
                targetPlaceKey: container.Place.Key,
                useBoundaryPolicy: true,
                nowMs);
            if (!allowed)
            {
                overallStatus = hopStatus;
                firstDeniedDetail = hopReason;
            }
        }

        return (overallStatus, allowedRecipients.Count > 0 ? null : firstDeniedDetail, allowedRecipients, decisions, expandedHolders);
    }

    private static (bool Allowed, string Status, string Reason) EvaluateProviderBoundaryTransmissionDryRun(
        CampaignRunner runner,
        CampaignContext readCtx,
        ResolvedEntity parentHolder,
        Definition stimulus,
        decimal rawAmount,
        string sourcePlaceKey,
        string targetPlaceKey,
        long nowMs)
    {
        bool defaultAllow = ContainerAllowsBoundary(runner.Rules, parentHolder, stimulus);
        bool allowed = AskTransmitReadOnly(
            runner,
            readCtx,
            stimulus,
            rawAmount,
            "contents",
            parentHolder.Place.Key,
            parentHolder.Kind,
            sourcePlaceKey,
            targetPlaceKey,
            defaultAllow,
            nowMs);
        if (allowed)
        {
            return (true, "transmitted", defaultAllow ? $"exposed contents of {parentHolder.Name}" : "allowed by systemic.transmit hook");
        }

        return (false, defaultAllow ? "hook_denied" : "blocked", defaultAllow ? "denied by systemic.transmit hook" : $"{parentHolder.Name} blocks {stimulus.Id}");
    }

    private static (bool Allowed, string Status, string Reason) EvaluateContainerTransmissionDryRun(
        CampaignRunner runner,
        CampaignContext readCtx,
        ResolvedEntity containerHolder,
        JsonElement containerJson,
        string? ownerModule,
        Definition? stimulus,
        decimal rawAmount,
        string? sourcePlaceKey,
        string targetPlaceKey,
        bool useBoundaryPolicy,
        long nowMs)
    {
        RuleSet rules = runner.Rules;
        bool sealedFlag = IsContainerSealed(containerHolder, containerJson);
        bool exposedContents = containerJson.TryGetProperty("exposed_contents", out JsonElement expEl) && expEl.ValueKind == JsonValueKind.True;
        bool blocksStim = stimulus is not null && MatchesStimulusRefList(rules, containerJson, "blocks_stimuli", ownerModule, stimulus);
        bool hasTransmits = containerJson.TryGetProperty("transmits", out JsonElement trEl) && trEl.ValueKind == JsonValueKind.Array && trEl.GetArrayLength() > 0;
        bool matchesTransmits = stimulus is not null && hasTransmits && MatchesStimulusRefList(rules, containerJson, "transmits", ownerModule, stimulus);

        bool defaultAllow = stimulus is not null
            ? (useBoundaryPolicy ? ContainerAllowsBoundary(rules, containerHolder, stimulus) : ContainerAllowsExternalContents(rules, containerHolder, stimulus))
            : !sealedFlag && exposedContents;

        bool allowed = stimulus is not null
            ? AskTransmitReadOnly(runner, readCtx, stimulus, rawAmount, "contents", containerHolder.Place.Key, containerHolder.Kind, sourcePlaceKey, targetPlaceKey, defaultAllow, nowMs)
            : defaultAllow;

        if (allowed)
        {
            string reason = !defaultAllow
                ? $"allowed by systemic.transmit hook through {containerHolder.Name}"
                : matchesTransmits
                    ? $"container {containerHolder.Name} transmits {stimulus!.Id} to exposed contents"
                    : $"container {containerHolder.Name} exposes contents";
            return (true, "transmitted", reason);
        }

        if (defaultAllow)
        {
            return (false, "hook_denied", $"blocked by systemic.transmit hook on {containerHolder.Name}");
        }

        if (blocksStim)
        {
            return (false, "blocked", $"container {containerHolder.Name} declares blocks_stimuli for {stimulus!.Id}");
        }

        if (sealedFlag)
        {
            return (false, "sealed", $"container {containerHolder.Name} is sealed");
        }

        if (hasTransmits && !matchesTransmits)
        {
            return (false, "blocked", $"container {containerHolder.Name} transmits only listed stimuli (excludes {stimulus?.Id ?? "stimulus"})");
        }

        return (false, "sealed", $"container {containerHolder.Name} shields contents (exposed_contents is false)");
    }

    /// <summary>Pure dry-run preview of delivering <paramref name="stimulus"/> to live <paramref name="targetPlace"/> (zero state mutation, zero RNG draws).</summary>
    internal static ExplainMaterialOutcome PreviewDelivery(
        CampaignRunner runner,
        Definition stimulus,
        decimal rawAmount,
        EntityPlace targetPlace,
        EntityPlace? sourcePlace = null,
        IReadOnlySet<string>? skipContentsExposureFor = null)
    {
        RuleSet rules = runner.Rules;
        ResolvedEntity? holder = Resolve(runner, targetPlace.Key, allowDice: false);
        if (holder is null)
        {
            return new ExplainMaterialOutcome(stimulus.QualifiedId, rawAmount, 0m, [], [], [], null, ["target_not_found"], []);
        }

        List<Definition> materials = BoundMaterialsOf(rules, holder.Tags);
        List<(Definition Source, ItemCopy? Item)> modifierEntries = [];
        if (holder.Creature is Creature creature)
        {
            modifierEntries.AddRange(creature.ModifierEntries());
        }
        else
        {
            if (holder.ItemCopy is ItemCopy targetItemCopy)
            {
                modifierEntries.Add((targetItemCopy.Item, targetItemCopy));
            }

            foreach (ActiveCondition active in holder.Conditions.Entries)
            {
                modifierEntries.Add((active.Condition, null));
            }
        }

        foreach (Definition mat in materials)
        {
            modifierEntries.Add((mat, null));
        }

        Evaluator evaluator = new(rules, dice: null);
        decimal effective = evaluator.AdjustStimulus(
            stimulus.Id,
            rawAmount,
            modifierEntries,
            holder.Creature,
            null,
            src => holder.Conditions.TryGetValues(src, out IReadOnlyDictionary<string, decimal> vals) ? vals : null);

        List<string> applied = [];
        List<string> removed = [];
        List<string> effects = [];
        string? transformTo = null;
        HashSet<string> slotsTransitioned = new(StringComparer.Ordinal);

        if (effective <= 0m)
        {
            effects.Add("immune");
        }
        else
        {
            // Changes a copy the way the delivery changes the holder, so each step sees what the one before it left.
            ConditionSet held = holder.Conditions.Copy();
            foreach (ActiveCondition active in holder.Conditions.Entries)
            {
                ConditionEndSpec? bestEnd = SelectBestEnd(rules, active.Condition, stimulus, effective);
                if (bestEnd is null)
                {
                    continue;
                }

                if (active.Slot is string slot)
                {
                    slotsTransitioned.Add(slot);
                }

                held.Remove(active.Condition);
                removed.Add(active.Condition.QualifiedId);
                if (bestEnd.TransformTo is string trId && holder.TransformInto is not null)
                {
                    transformTo = trId;
                    effects.Add($"transform:{trId}");
                    break;
                }

                if (bestEnd.BecomesRef is string becomesRef
                    && rules.Find(DefinitionTypes.Condition, becomesRef, out _, active.Condition.Module) is Definition replacement)
                {
                    held.Apply(replacement);
                    applied.Add(replacement.QualifiedId);
                    effects.Add($"end:{active.Condition.Id}->apply:{replacement.Id}");
                }
                else
                {
                    effects.Add($"end:{active.Condition.Id}");
                }
            }

            if (transformTo is null && holder.CanStoreConditions && materials.Count > 0)
            {
                Definition? previewArea = ResolveScopeArea(runner, holder);
                foreach ((Definition mat, MaterialCatchSpec caught) in SelectBestMaterialCatches(runner, materials, stimulus, effective, previewArea))
                {
                    if (caught.AccumulateConditionRef is string accRef
                        && rules.Find(DefinitionTypes.Condition, accRef, out _, mat.Module) is Definition accCond)
                    {
                        string? accSlot = ActiveCondition.ConditionSlotOf(accCond);
                        bool slotTaken = accSlot is not null
                            && held.FindInSlot(accSlot) is ActiveCondition inSlot
                            && inSlot.Condition != accCond;
                        if (slotTaken || (accSlot is not null && slotsTransitioned.Contains(accSlot)))
                        {
                            continue;
                        }

                        ActiveCondition? entry = held.Find(accCond);
                        decimal curVal = entry is not null && entry.Values.TryGetValue(caught.AccumulateValueKey, out decimal cur) ? cur : 0m;
                        decimal nextVal = curVal + (caught.AccumulateBy ?? effective);
                        decimal threshold = caught.AccumulateAt ?? 1m;
                        if (nextVal >= threshold)
                        {
                            held.Remove(accCond);
                            removed.Add(accCond.QualifiedId);
                            if (caught.TransformTo is string accTr && holder.TransformInto is not null)
                            {
                                transformTo = accTr;
                                effects.Add($"transform:{accTr}");
                                break;
                            }
                            else if (caught.AccumulateBecomesRef is string bRef
                                && rules.Find(DefinitionTypes.Condition, bRef, out _, mat.Module) is Definition bCond)
                            {
                                held.Apply(bCond);
                                applied.Add(bCond.QualifiedId);
                                effects.Add($"accumulate:{accCond.Id}->apply:{bCond.Id}");
                            }
                        }
                        else
                        {
                            held.Apply(accCond, values: new Dictionary<string, decimal> { [caught.AccumulateValueKey] = nextVal });
                            applied.Add(accCond.QualifiedId);
                            effects.Add($"accumulate:{accCond.Id}({nextVal:0.##}/{threshold:0.##})");
                        }
                    }
                    else if (caught.TransformTo is string immediateTrId)
                    {
                        if (holder.TransformInto is null)
                        {
                            continue;
                        }

                        transformTo = immediateTrId;
                        effects.Add($"transform:{immediateTrId}");
                        break;
                    }
                    else if (caught.BecomesRef is string applyRef
                        && rules.Find(DefinitionTypes.Condition, applyRef, out _, mat.Module) is Definition applyCond)
                    {
                        string? applySlot = ActiveCondition.ConditionSlotOf(applyCond);
                        if (applySlot is not null && (slotsTransitioned.Contains(applySlot) || held.FindInSlot(applySlot) is not null))
                        {
                            continue;
                        }

                        held.Apply(applyCond);
                        applied.Add(applyCond.QualifiedId);
                        effects.Add($"apply:{applyCond.Id}");
                        if (applySlot is not null)
                        {
                            slotsTransitioned.Add(applySlot);
                        }
                    }
                }
            }

            if (holder.Creature is not null
                && stimulus.Json.TryGetProperty("default_track", out JsonElement trackEl)
                && trackEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(trackEl.GetString()))
            {
                decimal floored = decimal.Floor(effective);
                if (floored > 0m)
                {
                    effects.Add($"damage:{trackEl.GetString()}({floored:0.##})");
                }
            }

            if (effects.Count == 0)
            {
                effects.Add("no_response");
            }
        }

        // Preview boundary transmission for worn items (on party member) and container children (on container).
        List<ExplainTransmissionDecision> transmissions = [];
        CampaignContext readCtx = new(runner, null, []);
        long nowMs = CurrentGameMs(runner);

        if (holder.Place.Kind == EntityPlaceKind.PartyMember && holder.Character is Character wearer)
        {
            SlotPlacement?[] placements = EquipmentSlots.Place(rules, wearer.Equipment);
            foreach (EnumeratedItemCopy worn in ItemPlaceResolver.EnumerateEquipment(rules, wearer))
            {
                Definition? actualSlot = worn.EquipmentIndex is int eqIdx && eqIdx >= 0 && eqIdx < placements.Length
                    ? placements[eqIdx]?.Slot
                    : null;
                bool defaultAllow = IsWornItemExposed(rules, worn.Copy.Item, actualSlot);
                bool allowed = AskTransmitReadOnly(runner, readCtx, stimulus, rawAmount, "worn", holder.Place.Key, holder.Kind, sourcePlace?.Key, worn.Place.Key, defaultAllow, nowMs);
                string st = allowed ? "transmitted" : (defaultAllow ? "hook_denied" : "shielded");
                string rsn = allowed
                    ? (defaultAllow ? $"worn {worn.Copy.DisplayName} is exposed" : $"allowed by systemic.transmit hook")
                    : (defaultAllow ? $"denied by systemic.transmit hook" : $"worn {worn.Copy.DisplayName} is not exposed");
                transmissions.Add(new ExplainTransmissionDecision("worn", holder.Place.Key, worn.Place.Key, allowed, st, rsn));
            }
        }

        if (HasContainerChildren(holder)
            && (skipContentsExposureFor is null || !skipContentsExposureFor.Contains(holder.Place.Key)))
        {
            bool defaultAllow = ContainerAllowsExternalContents(rules, holder, stimulus);
            foreach (string childKey in rules.Domains.EnumerateTargetChildren(readCtx, holder.Place.Key))
            {
                bool allowed = AskTransmitReadOnly(runner, readCtx, stimulus, rawAmount, "contents", holder.Place.Key, holder.Kind, sourcePlace?.Key, childKey, defaultAllow, nowMs);
                string st = allowed ? "transmitted" : (defaultAllow ? "hook_denied" : "sealed");
                string rsn = allowed
                    ? (defaultAllow ? $"{holder.Name} transmits {stimulus.Id} to {childKey}" : "allowed by systemic.transmit hook")
                    : (defaultAllow ? "denied by systemic.transmit hook" : $"{holder.Name} blocks/shields {stimulus.Id} from {childKey}");
                transmissions.Add(new ExplainTransmissionDecision("contents", holder.Place.Key, childKey, allowed, st, rsn));
            }
        }

        return new ExplainMaterialOutcome(
            stimulus.QualifiedId,
            rawAmount,
            effective,
            materials.Select(m => m.QualifiedId).ToList(),
            applied.Distinct(StringComparer.Ordinal).ToList(),
            removed.Distinct(StringComparer.Ordinal).ToList(),
            transformTo,
            effects,
            transmissions);
    }

    /// <summary>Static dry-run material preview when no live campaign runner is attached.</summary>
    internal static ExplainMaterialOutcome PreviewStatic(
        RuleSet rules,
        Definition stimulus,
        decimal rawAmount,
        IReadOnlySet<string> targetTags,
        IReadOnlySet<string>? activeConditionIds)
    {
        List<Definition> materials = BoundMaterialsOf(rules, targetTags);
        List<(Definition Source, ItemCopy? Item)> modifierEntries = materials.Select(m => (m, (ItemCopy?)null)).ToList();
        List<Definition> activeConds = [];
        if (activeConditionIds is not null)
        {
            foreach (string cid in activeConditionIds)
            {
                if (rules.Find(DefinitionTypes.Condition, cid, out _) is Definition c)
                {
                    activeConds.Add(c);
                    modifierEntries.Add((c, null));
                }
            }
        }

        Evaluator evaluator = new(rules, dice: null);
        decimal effective = evaluator.AdjustStimulus(stimulus.Id, rawAmount, modifierEntries, null, null, null);
        List<string> applied = [];
        List<string> removed = [];
        List<string> effects = [];
        string? transformTo = null;

        if (effective <= 0m)
        {
            effects.Add("immune");
        }
        else
        {
            HashSet<string> slotsTransitioned = new(StringComparer.Ordinal);
            ConditionSet held = new();
            foreach (Definition cond in activeConds)
            {
                held.Apply(cond);
            }

            foreach (Definition cond in activeConds)
            {
                ConditionEndSpec? bestEnd = SelectBestEnd(rules, cond, stimulus, effective);
                if (bestEnd is null)
                {
                    continue;
                }

                if (ActiveCondition.ConditionSlotOf(cond) is string endedSlot)
                {
                    slotsTransitioned.Add(endedSlot);
                }

                held.Remove(cond);
                removed.Add(cond.QualifiedId);
                if (bestEnd.TransformTo is string trId)
                {
                    transformTo = trId;
                    effects.Add($"transform:{trId}");
                    break;
                }

                if (bestEnd.BecomesRef is string becomesRef
                    && rules.Find(DefinitionTypes.Condition, becomesRef, out _, cond.Module) is Definition replacement)
                {
                    held.Apply(replacement);
                    applied.Add(replacement.QualifiedId);
                    effects.Add($"end:{cond.Id}->apply:{replacement.Id}");
                }
                else
                {
                    effects.Add($"end:{cond.Id}");
                }
            }

            if (transformTo is null && materials.Count > 0)
            {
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

                        string bucket = CatchBucketKey(rules, mat, caught);
                        if (!bestByBucket.TryGetValue(bucket, out (Definition Material, MaterialCatchSpec Catch) existing) || caught.AtLeast > existing.Catch.AtLeast)
                        {
                            bestByBucket[bucket] = (mat, caught);
                        }
                    }
                }

                foreach ((Definition mat, MaterialCatchSpec caught) in bestByBucket.Values)
                {
                    if (caught.TransformTo is string immediateTrId && caught.AccumulateConditionRef is null)
                    {
                        transformTo = immediateTrId;
                        effects.Add($"transform:{immediateTrId}");
                        break;
                    }

                    if (caught.BecomesRef is string applyRef
                        && rules.Find(DefinitionTypes.Condition, applyRef, out _, mat.Module) is Definition applyCond)
                    {
                        string? applySlot = ActiveCondition.ConditionSlotOf(applyCond);
                        if (applySlot is not null && (slotsTransitioned.Contains(applySlot) || held.FindInSlot(applySlot) is not null))
                        {
                            continue;
                        }

                        held.Apply(applyCond);
                        applied.Add(applyCond.QualifiedId);
                        effects.Add($"apply:{applyCond.Id}");
                        if (applySlot is not null)
                        {
                            slotsTransitioned.Add(applySlot);
                        }
                    }
                    else if (caught.AccumulateConditionRef is string accRef
                        && rules.Find(DefinitionTypes.Condition, accRef, out _, mat.Module) is Definition accCond)
                    {
                        if (ActiveCondition.ConditionSlotOf(accCond) is string accSlot
                            && (slotsTransitioned.Contains(accSlot) || (held.FindInSlot(accSlot) is ActiveCondition inSlot && inSlot.Condition != accCond)))
                        {
                            continue;
                        }

                        held.Apply(accCond);
                        applied.Add(accCond.QualifiedId);
                        effects.Add($"accumulate:{accCond.Id}");
                    }
                }
            }

            if (effects.Count == 0)
            {
                effects.Add("no_response");
            }
        }

        return new ExplainMaterialOutcome(
            stimulus.QualifiedId,
            rawAmount,
            effective,
            materials.Select(m => m.QualifiedId).ToList(),
            applied.Distinct(StringComparer.Ordinal).ToList(),
            removed.Distinct(StringComparer.Ordinal).ToList(),
            transformTo,
            effects,
            []);
    }

    private static bool AskTransmitReadOnly(
        CampaignRunner runner,
        CampaignContext readCtx,
        Definition stimulus,
        decimal rawAmount,
        string direction,
        string boundaryPlace,
        string boundaryKind,
        string? sourcePlace,
        string targetPlace,
        bool defaultAllow,
        long nowMs)
    {
        if (!runner.Rules.Domains.HookPoints.Contains(SystemicHooks.SystemicTransmit))
        {
            return defaultAllow;
        }

        SystemicTransmitAnswer? answer = runner.Rules.Domains.Ask(
            SystemicHooks.SystemicTransmit,
            readCtx,
            new SystemicTransmitQuery(
                stimulus.QualifiedId,
                rawAmount,
                direction,
                boundaryPlace,
                boundaryKind,
                sourcePlace,
                targetPlace,
                defaultAllow,
                nowMs));
        return answer?.Allow is bool decided ? decided : defaultAllow;
    }
}
