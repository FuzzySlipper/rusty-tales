using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>Projected state of one weighted pressure plate in an area.</summary>
public sealed record WeightedPlateInfo(int TriggerIndex, int X, int Y, bool Pressed, string? Id);

/// <summary>Projected state of one currently open vertical pit cell in an area.</summary>
public sealed record ActivePitInfo(int CellIndex, int X, int Y, Definition TargetArea, int DestX, int DestY);

public sealed partial class CampaignRunner
{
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
            int? charges = ItemProperties.InitialCharges(item);
            AddFloorItemToState(state, area, x, y, new ItemCopy(item, identified, Cursed: false, charges), count);
            index++;
        }
    }

    private static void AddFloorItemToState(CampaignState state, Definition area, int x, int y, ItemCopy copy, int count = 1)
    {
        if (count <= 0)
        {
            return;
        }

        FloorItem? existing = state.FloorItems.FirstOrDefault(s =>
            s.Area == area
            && s.X == x
            && s.Y == y
            && s.Copy.Item == copy.Item
            && s.Copy.Identified == copy.Identified
            && s.Copy.Cursed == copy.Cursed
            && s.Copy.Charges == copy.Charges);
        if (existing is not null)
        {
            existing.Count += count;
            return;
        }

        state.FloorItems.Add(new FloorItem
        {
            Area = area,
            X = x,
            Y = y,
            Copy = copy,
            Count = count,
        });
    }

    /// <summary>Returns all persistent floor item stacks resting at <c>(x, y)</c> in <paramref name="area"/>.</summary>
    public IReadOnlyList<FloorItem> FloorItemsAt(Definition area, int x, int y)
    {
        return _state.FloorItems.Where(s => s.Area == area && s.X == x && s.Y == y && s.Count > 0).ToList();
    }

    /// <summary>Returns all persistent floor item stacks resting in <paramref name="area"/> (or the current area).</summary>
    public IReadOnlyList<FloorItem> FloorItemsInArea(Definition? area = null)
    {
        Definition targetArea = area ?? _state.Area;
        return _state.FloorItems.Where(s => s.Area == targetArea && s.Count > 0).ToList();
    }

    private void RemoveFloorItem(FloorItem stack, int count = 1)
    {
        stack.Count -= count;
        if (stack.Count <= 0)
        {
            _state.FloorItems.Remove(stack);
        }
    }

    private bool TryTakePackCopy(int? member, string itemOrPlace, string verb, List<PlayFact> facts, out Character actor, out Pack sourcePack, out int cellIndex, out ItemCopy copy)
    {
        actor = null!;
        sourcePack = null!;
        cellIndex = -1;
        copy = null!;

        if (member is int memberIdx)
        {
            if (!TryPartyMember(memberIdx, verb, out Character chosen, facts))
            {
                return false;
            }

            actor = chosen;
            return TryLocateItemInPack(chosen, itemOrPlace, verb, facts, out sourcePack, out cellIndex, out copy);
        }

        if (_state.Party.Count == 0)
        {
            facts.Add(new RefusedFact("There is no party member here."));
            return false;
        }

        if (Packs.Shared)
        {
            actor = _state.Party[0];
            return TryLocateItemInPack(actor, itemOrPlace, verb, facts, out sourcePack, out cellIndex, out copy);
        }

        foreach (Character candidate in _state.Party)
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
        pack = Packs.PackOf(_state, character);
        cellIndex = -1;
        copy = null!;

        if (_rules.Find(DefinitionTypes.Item, itemOrPlace, out _) is Definition item)
        {
            cellIndex = pack.IndexOf(item);
            if (cellIndex < 0)
            {
                facts.Add(new RefusedFact($"{item.Name} is not in {PackLabel(character)}. {CarriedGuidance(character)}"));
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

        if (TryResolvePackSource(character, itemOrPlace, verb, facts, out CellPlace? resolvedSource, out ItemCopy? resolvedCopy)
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
            facts.Add(new RefusedFact($"'{itemOrPlace}' is not in {PackLabel(character)}. {CarriedGuidance(character)}"));
        }

        return false;
    }

    private void DropItem(int? member, string itemOrPlace, DiceRoller dice, List<PlayFact> facts)
    {
        if (!TryTakePackCopy(member, itemOrPlace, "drop", facts, out Character actor, out Pack pack, out int cellIndex, out ItemCopy copy))
        {
            return;
        }

        pack.RemoveAt(cellIndex);
        AddFloorItemToState(_state, _state.Area, _state.X, _state.Y, copy);
        facts.Add(new TextFact($"{actor.Name} drops {copy.DisplayName} onto the floor."));
        SyncWeightedTriggers(_state.Area, dice, facts);
    }

    private void TakeItem(int? member, string? itemToken, DiceRoller dice, List<PlayFact> facts)
    {
        IReadOnlyList<FloorItem> here = FloorItemsAt(_state.Area, _state.X, _state.Y);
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
            Definition? byDef = _rules.Find(DefinitionTypes.Item, itemToken, out _);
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
        if (Packs.Shared)
        {
            if (_state.Inventory.FreeCell(Packs.Spaces) < 0)
            {
                facts.Add(new RefusedFact("the party pack is full."));
                return;
            }

            targetPack = _state.Inventory;
            recipient = member is int m && m >= 1 && m <= _state.Party.Count ? _state.Party[m - 1] : (_state.Party.Count > 0 ? _state.Party[0] : null);
        }
        else if (member is int explicitMember)
        {
            if (!TryPartyMember(explicitMember, "take", out Character chosenMember, facts))
            {
                return;
            }

            if (chosenMember.Pack.FreeCell(Packs.Spaces) < 0)
            {
                facts.Add(new RefusedFact($"{chosenMember.Name}'s pack is full."));
                return;
            }

            recipient = chosenMember;
            targetPack = chosenMember.Pack;
        }
        else
        {
            recipient = _state.Party.FirstOrDefault(c => c.Pack.FreeCell(Packs.Spaces) >= 0);
            if (recipient is null)
            {
                facts.Add(new RefusedFact("every party member's pack is full."));
                return;
            }

            targetPack = recipient.Pack;
        }

        ItemCopy pickedCopy = chosen.Copy;
        RemoveFloorItem(chosen, 1);
        targetPack.Add(pickedCopy);
        string who = Packs.Shared ? (recipient?.Name ?? "The party") : recipient!.Name;
        facts.Add(new TextFact($"{who} picks up {pickedCopy.DisplayName}."));
        SyncWeightedTriggers(_state.Area, dice, facts);
    }

    private void ThrowItem(int? member, string itemOrPlace, string? directionToken, DiceRoller dice, List<PlayFact> facts)
    {
        Facing direction = _state.Facing;
        if (!string.IsNullOrWhiteSpace(directionToken) && !Facings.TryParse(directionToken, out direction))
        {
            facts.Add(new RefusedFact($"'{directionToken}' is not a direction: {string.Join(", ", Facings.Names)}."));
            return;
        }

        if (!TryResolveThrowerAndPackCopy(member, itemOrPlace, dice, facts, out Character actor, out int memberIndex, out Pack pack, out int cellIndex, out ItemCopy copy))
        {
            return;
        }

        Definition? defaultCombat = CombatDefinitionFor(null);
        Evaluator readinessEval = new(_rules, dice);
        if (defaultCombat is not null)
        {
            Combatant actorCombatant = BuildPartyCombatant(actor, defaultCombat, readinessEval);
            if (actorCombatant.Defeated)
            {
                facts.Add(new RefusedFact($"{actor.Name} is unable to act."));
                return;
            }

            if (IncapacitatingConditionPersistingPastTurnStart(actor) is Definition preventing)
            {
                facts.Add(new RefusedFact($"{actor.Name} cannot act while {preventing.Name.ToLowerInvariant()}."));
                return;
            }
        }

        AreaClock clock = EvaluateClock(_state.Area);
        if (clock.IsPhased && _state.CooldownOf(actor) is int cooldown && cooldown > 0)
        {
            facts.Add(new RefusedFact($"{actor.Name} is recovering ({cooldown} {(cooldown == 1 ? "tick" : "ticks")} left)."));
            return;
        }

        // Trace flight path before committing item removal / turn lifecycle.
        Definition landArea = _state.Area;
        AreaMap map = Map(landArea);
        int cx = _state.X;
        int cy = _state.Y;
        bool hitWall = false;
        ActiveActor? hitHostile = null;
        bool fellInPit = false;
        List<string> crossedIllusions = [];

        for (int step = 0; step < MaxThrowDistance; step++)
        {
            Edge rawEdge = map.EdgeOf(cx, cy, direction);
            Edge effectiveEdge = AreaMap.EffectiveEdge(EdgeFor(map, cx, cy, direction), direction);
            if (rawEdge == Edge.Illusory && effectiveEdge == Edge.Illusory)
            {
                crossedIllusions.Add(_state.EdgeKey(landArea, new AreaEdge(cx, cy, direction)));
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

            if (_rules.AreaTilemaps.TryGetValue(landArea, out ResolvedTilemap? tilemap)
                && !IsTilemapCellPassable(landArea, tilemap, nx, ny, out _))
            {
                hitWall = true;
                break;
            }

            cx = nx;
            cy = ny;

            IReadOnlyList<ActiveActor> occupants = ActorsAt(landArea, cx, cy);
            ActiveActor? hostile = occupants.FirstOrDefault(a => a.Monster is not null);
            if (hostile is not null)
            {
                hitHostile = hostile;
                break;
            }

            if (ActivePitAt(landArea, cx, cy) is ActivePitInfo pit)
            {
                fellInPit = true;
                landArea = pit.TargetArea;
                cx = pit.DestX;
                cy = pit.DestY;
                break;
            }
        }

        if (hitHostile is not null && (CombatDefinitionFor(hitHostile) ?? defaultCombat) is Definition hostileCombat)
        {
            (bool canAct, bool defeated, HashSet<Definition> appliedThisTurn) = BeginPartyMemberTurn(memberIndex, hostileCombat, dice, facts);
            HashSet<string> provoked = [];
            if (canAct && !defeated && !_state.Ended && !IsAwaitingInput())
            {
                pack.RemoveAt(cellIndex);
                foreach (string illusionKey in crossedIllusions)
                {
                    if (_state.FoundIllusions.Add(illusionKey))
                    {
                        facts.Add(new TextFact($"The thrown {copy.DisplayName} passes straight through an illusory wall!"));
                    }
                }

                if (clock.IsPhased)
                {
                    _state.SetCooldown(actor, clock.PartyCooldownTicks);
                }

                provoked.Add(hitHostile.Id);
                ApplyThrownItemToHostile(actor, copy, hitHostile, hostileCombat, dice, facts);
                AddFloorItemToState(_state, landArea, cx, cy, copy);
                SyncWeightedTriggers(landArea, dice, facts);
            }

            if (!defeated && !_state.Ended && !IsAwaitingInput())
            {
                FinishPartyMemberTurn(memberIndex, hostileCombat, appliedThisTurn, dice, facts);
            }

            if (!clock.IsPhased && !_state.Ended && !IsAwaitingInput())
            {
                TickPartyRoundConditions(hostileCombat, dice, facts, skipMemberIndex: memberIndex);
            }

            if (!clock.IsPhased && !_state.Ended && !IsAwaitingInput())
            {
                ResolveHostileActorTurns(provoked, dice, facts);
            }

            return;
        }

        pack.RemoveAt(cellIndex);
        foreach (string illusionKey in crossedIllusions)
        {
            if (_state.FoundIllusions.Add(illusionKey))
            {
                facts.Add(new TextFact($"The thrown {copy.DisplayName} passes straight through an illusory wall!"));
            }
        }

        if (clock.IsPhased)
        {
            _state.SetCooldown(actor, clock.PartyCooldownTicks);
        }

        AddFloorItemToState(_state, landArea, cx, cy, copy);
        if (fellInPit)
        {
            facts.Add(new TextFact($"{actor.Name} throws {copy.DisplayName} {Facings.Name(direction)}; it plunges down an open pit into {landArea.Name}!"));
        }
        else if (hitHostile is not null)
        {
            facts.Add(new TextFact($"{actor.Name} throws {copy.DisplayName} at {hitHostile.Name}."));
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
        if (landArea != _state.Area)
        {
            SyncWeightedTriggers(_state.Area, dice, facts);
        }
    }

    private bool TryResolveThrowerAndPackCopy(
        int? member,
        string itemOrPlace,
        DiceRoller dice,
        List<PlayFact> facts,
        out Character actor,
        out int memberIndex,
        out Pack sourcePack,
        out int cellIndex,
        out ItemCopy copy)
    {
        actor = null!;
        memberIndex = 0;
        sourcePack = null!;
        cellIndex = -1;
        copy = null!;

        if (member is int explicitMember)
        {
            if (!TryTakePackCopy(explicitMember, itemOrPlace, "throw", facts, out actor, out sourcePack, out cellIndex, out copy))
            {
                return false;
            }

            memberIndex = explicitMember;
            return true;
        }

        if (_state.Party.Count == 0)
        {
            facts.Add(new RefusedFact("There is no party member here."));
            return false;
        }

        Definition? combatDef = CombatDefinitionFor(null);
        Evaluator evaluator = new(_rules, dice);
        AreaClock clock = EvaluateClock(_state.Area);

        bool IsReady(Character c) =>
            (combatDef is null || (!IsCharacterDefeated(c, combatDef, evaluator) && IncapacitatingConditionPersistingPastTurnStart(c) is null))
            && (!clock.IsPhased || _state.CooldownOf(c) <= 0);

        if (Packs.Shared)
        {
            Character? ready = _state.Party.FirstOrDefault(IsReady) ?? _state.Party[0];
            if (!TryLocateItemInPack(ready, itemOrPlace, "throw", facts, out sourcePack, out cellIndex, out copy))
            {
                return false;
            }

            actor = ready;
            memberIndex = _state.Party.IndexOf(ready) + 1;
            return true;
        }

        // Prefer a ready member carrying the item; fall back to any carrier so the caller gets the specific refusal (defeated/recovering).
        Character? fallback = null;
        Pack? fallbackPack = null;
        int fallbackCell = -1;
        ItemCopy? fallbackCopy = null;
        for (int i = 0; i < _state.Party.Count; i++)
        {
            Character candidate = _state.Party[i];
            List<PlayFact> probe = [];
            if (!TryLocateItemInPack(candidate, itemOrPlace, "throw", probe, out Pack candPack, out int candCell, out ItemCopy candCopy))
            {
                continue;
            }

            if (IsReady(candidate))
            {
                actor = candidate;
                memberIndex = i + 1;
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
            memberIndex = _state.Party.IndexOf(fallback) + 1;
            sourcePack = fallbackPack!;
            cellIndex = fallbackCell;
            copy = fallbackCopy!;
            return true;
        }

        facts.Add(new RefusedFact($"No party member carries '{itemOrPlace}' in their pack."));
        return false;
    }

    private void ApplyThrownItemToHostile(Character thrower, ItemCopy copy, ActiveActor hostile, Definition combatDef, DiceRoller dice, List<PlayFact> facts)
    {
        ActorCombatantState cState = EnsureHostileState(_state.Area, hostile, dice);
        if (cState.Members.All(m => m.Defeated))
        {
            cState.Defeated = true;
            return;
        }

        Evaluator evaluator = new(_rules, dice);
        Combatant throwerCombatant = BuildPartyCombatant(thrower, combatDef, evaluator);
        decimal damage = 1;
        if (_rules.TryExpression(copy.Item, "$.parameters.damage", out CompiledExpression? dmgExpr) && dmgExpr is not null)
        {
            damage = Math.Max(1, evaluator.Evaluate(dmgExpr, throwerCombatant.Creature, null).Number);
        }

        List<Combatant> enemySide = cState.Members.Select(m => RebuildMonsterCombatant(hostile.Monster!, m)).ToList();
        Combatant? target = enemySide.FirstOrDefault(e => !e.Defeated);
        if (target is null)
        {
            return;
        }

        Definition primaryTrack = _rules.Reference(combatDef, "$.track");
        decimal adjusted = evaluator.AdjustDamage(target.Creature, throwerCombatant.Creature, "physical", damage);
        TrackOperations.Damage(evaluator, target.Creature, primaryTrack, adjusted);
        decimal afterHp = evaluator.TrackCurrent(target.Creature, primaryTrack);
        facts.Add(new TextFact($"{thrower.Name} throws {copy.DisplayName}, striking {target.DisplayName} for {adjusted} damage ({afterHp} {primaryTrack.Name} left)!"));

        for (int i = 0; i < cState.Members.Count; i++)
        {
            SyncMemberFromCombatant(cState.Members[i], enemySide[i], combatDef, evaluator);
        }

        if (cState.Members.All(m => m.Defeated))
        {
            cState.Defeated = true;
            HandleHostilePackDefeated(hostile, cState, combatDef, dice, facts);
        }
    }

    /// <summary>Returns all weighted pressure plates declared in <paramref name="area"/> (or the current area) with live depressed state.</summary>
    public IReadOnlyList<WeightedPlateInfo> ActiveWeightedPlates(Definition? area = null)
    {
        Definition targetArea = area ?? _state.Area;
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
                plates.Add(new WeightedPlateInfo(index, at[0].GetInt32(), at[1].GetInt32(), _state.PressedTriggers.Contains(key), id));
            }

            index++;
        }

        return plates;
    }

    /// <summary>Re-evaluates every <c>weight_triggered: true</c> pressure plate in <paramref name="area"/>.</summary>
    internal void SyncWeightedTriggers(Definition area, DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.Ended || IsAwaitingInput() || !area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            if (_state.Ended || IsAwaitingInput())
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
            bool hasWeight = (_state.Area == area && _state.X == tx && _state.Y == ty)
                || FloorItemsAt(area, tx, ty).Count > 0
                || ActorsAt(area, tx, ty).Count > 0;
            bool guardOk = !trigger.TryGetProperty("when", out _) || IsTrue(area, $"{path}.when");
            bool shouldBePressed = hasWeight && guardOk;

            string key = $"{area.QualifiedId}@trigger:{index}";
            bool wasPressed = _state.PressedTriggers.Contains(key);
            if (shouldBePressed && !wasPressed)
            {
                _state.PressedTriggers.Add(key);
                ApplyFloorTrigger(area, trigger, path, dice, facts);
            }
            else if (!shouldBePressed && wasPressed)
            {
                _state.PressedTriggers.Remove(key);
                ReleaseWeightedTrigger(area, trigger, path, dice, facts);
            }

            index++;
        }
    }

    private void ReleaseWeightedTrigger(Definition area, JsonElement trigger, string path, DiceRoller dice, List<PlayFact> facts)
    {
        bool hasRelease = trigger.TryGetProperty("on_release", out JsonElement onRelease);
        bool releaseHandledDoor = hasRelease && onRelease.TryGetProperty("close", out _);
        bool releaseHandledCells = hasRelease && (onRelease.TryGetProperty("open_cells", out _) || onRelease.TryGetProperty("close_cells", out _) || onRelease.TryGetProperty("toggle_cells", out _));

        if (hasRelease && onRelease.TryGetProperty("text", out JsonElement textEl))
        {
            facts.Add(new TextFact(textEl.GetString()!));
        }

        if (releaseHandledDoor)
        {
            CloseDoorById(area, onRelease.GetProperty("close").GetString()!);
        }
        else if (trigger.TryGetProperty("open", out JsonElement openedDoorEl))
        {
            CloseDoorById(area, openedDoorEl.GetString()!);
        }

        if (releaseHandledCells)
        {
            ApplyTriggerCellChanges(area, onRelease);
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
                    OpenCellOverride(area, cell[0].GetInt32(), cell[1].GetInt32());
                }
            }
        }

        if (hasRelease && onRelease.TryGetProperty("set", out JsonElement releaseSet))
        {
            foreach (JsonProperty prop in releaseSet.EnumerateObject())
            {
                string valuePath = $"{path}.on_release.set.{prop.Name}";
                Definition variable = _rules.Reference(area, valuePath);
                Value value = Evaluate(area, valuePath, dice);
                bool areaScoped = variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area";
                if (areaScoped)
                {
                    _state.ValuesFor(area)[variable.Id] = value;
                }
                else
                {
                    _state.Variables[variable.Id] = value;
                }

                facts.Add(new VariableFact(variable.Id, value));
            }
        }

        if (hasRelease && onRelease.TryGetProperty("event", out _))
        {
            RunChain(_rules.Reference(area, $"{path}.on_release.event"), dice, facts);
        }
    }

    private void OpenCellOverride(Definition area, int cx, int cy)
    {
        string cellKey = _state.CellKey(area, cx, cy);
        _state.ClosedCells.Remove(cellKey);
        _state.OpenedCells.Add(cellKey);
    }

    private void CloseCellOverride(Definition area, int cx, int cy)
    {
        string cellKey = _state.CellKey(area, cx, cy);
        _state.OpenedCells.Remove(cellKey);
        if (IsTilemapCellConditional(area, cx, cy) || IsTilemapCellPassableWithoutOverrides(area, cx, cy))
        {
            _state.ClosedCells.Add(cellKey);
        }
    }

    private void ApplyTriggerCellChanges(Definition area, JsonElement container)
    {
        if (container.TryGetProperty("open_cells", out JsonElement openCells))
        {
            foreach (JsonElement cell in openCells.EnumerateArray())
            {
                OpenCellOverride(area, cell[0].GetInt32(), cell[1].GetInt32());
            }
        }

        if (container.TryGetProperty("close_cells", out JsonElement closeCells))
        {
            foreach (JsonElement cell in closeCells.EnumerateArray())
            {
                CloseCellOverride(area, cell[0].GetInt32(), cell[1].GetInt32());
            }
        }

        if (container.TryGetProperty("toggle_cells", out JsonElement toggleCells))
        {
            foreach (JsonElement cell in toggleCells.EnumerateArray())
            {
                int cx = cell[0].GetInt32();
                int cy = cell[1].GetInt32();
                string cellKey = _state.CellKey(area, cx, cy);
                bool conditional = IsTilemapCellConditional(area, cx, cy);
                bool defaultPassable = IsTilemapCellPassableWithoutOverrides(area, cx, cy);
                bool currentlyOpen = !_state.ClosedCells.Contains(cellKey)
                    && (_state.OpenedCells.Contains(cellKey) || defaultPassable);
                if (currentlyOpen)
                {
                    _state.OpenedCells.Remove(cellKey);
                    if (conditional || defaultPassable)
                    {
                        _state.ClosedCells.Add(cellKey);
                    }
                }
                else
                {
                    _state.ClosedCells.Remove(cellKey);
                    if (conditional || !defaultPassable)
                    {
                        _state.OpenedCells.Add(cellKey);
                    }
                }
            }
        }
    }

    /// <summary>Consumes one copy of <paramref name="requiredItem"/> from party packs or equipment.</summary>
    internal bool TryConsumeCarriedItem(Definition requiredItem)
    {
        int sharedIdx = _state.Inventory.IndexOf(requiredItem);
        if (sharedIdx >= 0)
        {
            _state.Inventory.RemoveAt(sharedIdx);
            return true;
        }

        foreach (Character member in _state.Party)
        {
            int packIdx = member.Pack.IndexOf(requiredItem);
            if (packIdx >= 0)
            {
                member.Pack.RemoveAt(packIdx);
                return true;
            }
        }

        foreach (Character member in _state.Party)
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
        if (CellOf(area, x, y) is not (JsonElement cell, int cellIndex)
            || !cell.TryGetProperty("pit", out JsonElement pit))
        {
            return null;
        }

        string path = $"$.cells[{cellIndex}].pit";
        if (pit.TryGetProperty("when", out _) && !IsTrue(area, $"{path}.when"))
        {
            return null;
        }

        Definition targetArea = pit.TryGetProperty("to_area", out _)
            ? _rules.Reference(area, $"{path}.to_area")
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
        Definition targetArea = area ?? _state.Area;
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

    private bool TryTriggerCellPit(DiceRoller dice, List<PlayFact> facts)
    {
        Definition sourceArea = _state.Area;
        if (ActivePitAt(sourceArea, _state.X, _state.Y) is not ActivePitInfo pit)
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

        if (_state.Ended)
        {
            return true;
        }

        _state.Area = pit.TargetArea;
        _state.X = pit.DestX;
        _state.Y = pit.DestY;
        if (pitJson.TryGetProperty("to_entry", out JsonElement entryEl)
            && pit.TargetArea.Json.TryGetProperty("entries", out JsonElement entries)
            && entries.TryGetProperty(entryEl.GetString()!, out JsonElement entryObj)
            && entryObj.TryGetProperty("facing", out JsonElement facingEl)
            && Facings.TryParse(facingEl.GetString()!, out Facing parsedFacing))
        {
            _state.Facing = parsedFacing;
        }

        if (pit.TargetArea != sourceArea)
        {
            SnapScheduledActors(_state.Area);
            InitializeHostileActors(_state.Area, dice);
        }

        ClearPresentation();
        RecordExploredCells();
        facts.Add(new MovedFact(_state.X, _state.Y, _state.Facing));
        SyncWeightedTriggers(sourceArea, dice, facts);
        if (pit.TargetArea != sourceArea)
        {
            SyncWeightedTriggers(pit.TargetArea, dice, facts);
        }

        return true;
    }

    private void ApplyPitFallDamage(Definition area, JsonElement pitJson, string path, DiceRoller dice, List<PlayFact> facts)
    {
        Definition? combatDef = CombatDefinitionFor(null);
        Definition? track = pitJson.TryGetProperty("track", out _)
            ? _rules.Reference(area, $"{path}.track")
            : combatDef is not null
                ? _rules.Reference(combatDef, "$.track")
                : _rules.Tracks.Values.FirstOrDefault();
        if (track is null)
        {
            return;
        }

        string damageType = pitJson.TryGetProperty("damage_type", out JsonElement dtEl) ? dtEl.GetString()! : "physical";
        Evaluator evaluator = new(_rules, dice);
        CompiledExpression expr = _rules.Expression(area, $"{path}.damage");
        foreach (Character member in _state.Party)
        {
            if (combatDef is not null && IsCharacterDefeated(member, combatDef, evaluator))
            {
                continue;
            }

            Combatant combatant = combatDef is not null
                ? BuildPartyCombatant(member, combatDef, evaluator)
                : Combatant.FromCharacter(_rules, member);
            Scope scope = SceneScope(combatant.Creature, null, area: area);
            decimal raw = Math.Max(0, evaluator.Evaluate(expr, scope).Number);
            decimal adjusted = evaluator.AdjustDamage(combatant.Creature, null, damageType, raw);
            if (adjusted <= 0)
            {
                continue;
            }

            decimal applied = TrackOperations.Damage(evaluator, combatant.Creature, track, adjusted);
            SyncCharacterFromCombatant(member, combatant);
            facts.Add(new TextFact($"{member.Name} takes {applied} {damageType} fall damage ({member.Tracks[track.Id].Current} {track.Name} left)."));
        }

        if (combatDef is not null && LivingPartyMemberIndices(combatDef, evaluator).Count == 0)
        {
            HandleOnMapPartyDefeat(dice, facts);
        }
    }
}
