using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>An interactive cell or wall-face feature available at the party's current cell and facing.</summary>
public sealed record AvailableInteraction(string Label, Facing? Direction, string Command);

public sealed partial class CampaignRunner
{
    /// <summary>
    /// Lists explicit <c>interact: true</c> cell events and triggers currently reachable
    /// at the party's cell and facing.
    /// </summary>
    public IReadOnlyList<AvailableInteraction> AvailableInteractions()
    {
        Definition area = _state.Area;
        int px = _state.X;
        int py = _state.Y;
        string facingName = Facings.Name(_state.Facing);
        List<AvailableInteraction> list = [];

        if (CellOf(area, px, py) is (JsonElement cell, int cellIndex))
        {
            ResolvedCellPrefab? prefab = Prefabs.ResolveCellPrefab(area, cellIndex);
            bool hasCellInteract = cell.TryGetProperty("interact", out JsonElement cellInteract) && cellInteract.GetBoolean()
                && cell.TryGetProperty("event", out _);
            bool hasPrefabInteract = !hasCellInteract && !cell.TryGetProperty("event", out _)
                && prefab is { Visible: true, DefaultInteract: true, DefaultEvent: not null };

            if ((hasCellInteract || hasPrefabInteract)
                && (!cell.TryGetProperty("facing", out JsonElement cellFacing) || cellFacing.GetString() == facingName)
                && (!cell.TryGetProperty("when", out _) || IsTrue(area, $"$.cells[{cellIndex}].when")))
            {
                bool fired = cell.TryGetProperty("once", out JsonElement cellOnce) && cellOnce.GetBoolean()
                    && _state.Fired.Contains($"{area.QualifiedId}@{px},{py}");
                if (!fired)
                {
                    string label = cell.TryGetProperty("label", out JsonElement labelEl) && !string.IsNullOrWhiteSpace(labelEl.GetString())
                        ? labelEl.GetString()!
                        : !string.IsNullOrWhiteSpace(prefab?.Label)
                            ? prefab!.Label!
                            : "Examine";
                    Facing? dir = cell.TryGetProperty("facing", out JsonElement fEl) && Facings.TryParse(fEl.GetString()!, out Facing parsed)
                        ? parsed
                        : null;
                    list.Add(new AvailableInteraction(label, dir, dir is Facing d ? $"interact {Facings.Name(d)}" : "interact"));
                }
            }
        }

        if (area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            int index = 0;
            foreach (JsonElement trigger in triggers.EnumerateArray())
            {
                if (trigger.TryGetProperty("interact", out JsonElement trigInteract) && trigInteract.GetBoolean())
                {
                    JsonElement at = trigger.GetProperty("at");
                    if (at[0].GetInt32() == px && at[1].GetInt32() == py
                        && (!trigger.TryGetProperty("facing", out JsonElement trigFacing) || trigFacing.GetString() == facingName)
                        && (!trigger.TryGetProperty("when", out _) || IsTrue(area, $"$.triggers[{index}].when")))
                    {
                        bool once = !trigger.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
                        if (!once || !_state.Fired.Contains($"{area.QualifiedId}@trigger:{index}"))
                        {
                            string label = trigger.TryGetProperty("label", out JsonElement labelEl) && !string.IsNullOrWhiteSpace(labelEl.GetString())
                                ? labelEl.GetString()!
                                : "Interact";
                            Facing? dir = trigger.TryGetProperty("facing", out JsonElement fEl) && Facings.TryParse(fEl.GetString()!, out Facing parsed)
                                ? parsed
                                : null;
                            list.Add(new AvailableInteraction(label, dir, dir is Facing d ? $"interact {Facings.Name(d)}" : "interact"));
                        }
                    }
                }

                index++;
            }
        }

        return list;
    }

    private void Interact(string? direction, DiceRoller dice, List<PlayFact> facts)
    {
        TryInteract(direction, dice, facts, quietRefusal: false);
    }

    internal bool TryInteract(string? direction, DiceRoller dice, List<PlayFact> facts, bool quietRefusal)
    {
        Facing targetFacing;
        if (direction is null)
        {
            targetFacing = _state.Facing;
        }
        else if (!Facings.TryParse(direction, out targetFacing))
        {
            if (!quietRefusal)
            {
                facts.Add(new RefusedFact($"'{direction}' is not a direction: {string.Join(", ", Facings.Names)}."));
            }

            return false;
        }

        Definition area = _state.Area;
        int px = _state.X;
        int py = _state.Y;
        string facingName = Facings.Name(targetFacing);
        bool activated = false;

        if (CellOf(area, px, py) is (JsonElement cell, int cellIndex))
        {
            ResolvedCellPrefab? prefab = Prefabs.ResolveCellPrefab(area, cellIndex);
            bool hasCellInteract = cell.TryGetProperty("interact", out JsonElement cellInteract) && cellInteract.GetBoolean()
                && cell.TryGetProperty("event", out _);
            bool hasPrefabInteract = !hasCellInteract && !cell.TryGetProperty("event", out _)
                && prefab is { Visible: true, DefaultInteract: true, DefaultEvent: not null };

            if ((hasCellInteract || hasPrefabInteract)
                && (!cell.TryGetProperty("facing", out JsonElement cellFacing) || cellFacing.GetString() == facingName)
                && (!cell.TryGetProperty("when", out _) || IsTrue(area, $"$.cells[{cellIndex}].when")))
            {
                bool once = cell.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean();
                string key = $"{area.QualifiedId}@{px},{py}";
                if (!once || _state.Fired.Add(key))
                {
                    activated = true;
                    Definition evt = hasCellInteract
                        ? _rules.Reference(area, $"$.cells[{cellIndex}].event")
                        : prefab!.DefaultEvent!;
                    Chain.Run(evt, dice, facts);
                }
            }
        }

        if (!_state.Ended && !IsAwaitingInput() && _state.Area == area && _state.X == px && _state.Y == py
            && area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            int index = 0;
            foreach (JsonElement trigger in triggers.EnumerateArray())
            {
                if (_state.Ended || IsAwaitingInput() || _state.Area != area || _state.X != px || _state.Y != py)
                {
                    break;
                }

                if (trigger.TryGetProperty("interact", out JsonElement trigInteract) && trigInteract.GetBoolean())
                {
                    string path = $"$.triggers[{index}]";
                    JsonElement at = trigger.GetProperty("at");
                    if (at[0].GetInt32() == px && at[1].GetInt32() == py
                        && (!trigger.TryGetProperty("facing", out JsonElement trigFacing) || trigFacing.GetString() == facingName)
                        && (!trigger.TryGetProperty("when", out _) || IsTrue(area, $"{path}.when")))
                    {
                        bool once = !trigger.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
                        string triggerKey = $"{area.QualifiedId}@trigger:{index}";
                        if (!once || !_state.Fired.Contains(triggerKey))
                        {
                            if (trigger.TryGetProperty("requires_item", out _))
                            {
                                Definition requiredItem = _rules.Reference(area, $"{path}.requires_item");
                                if (!_state.CarriedItems.Contains(requiredItem))
                                {
                                    string missingText = trigger.TryGetProperty("missing_item_text", out JsonElement missingEl) && !string.IsNullOrWhiteSpace(missingEl.GetString())
                                        ? missingEl.GetString()!
                                        : $"You need {requiredItem.Name}.";
                                    facts.Add(new RefusedFact(missingText));
                                    activated = true;
                                    index++;
                                    continue;
                                }

                                if (trigger.TryGetProperty("consume_item", out JsonElement consumeEl) && consumeEl.GetBoolean())
                                {
                                    Puzzles.TryConsumeCarriedItem(requiredItem);
                                }
                            }

                            if (once)
                            {
                                _state.Fired.Add(triggerKey);
                            }

                            activated = true;
                            ApplyFloorTrigger(area, trigger, path, dice, facts);
                        }
                    }
                }

                index++;
            }
        }

        if (!activated && !quietRefusal)
        {
            facts.Add(new RefusedFact($"there is nothing to interact with facing {facingName}."));
        }

        return activated;
    }

    private bool TryCrossSectorExit(Definition area, Facing direction, DiceRoller dice, List<PlayFact> facts)
    {
        if (!area.Json.TryGetProperty("exits", out JsonElement exits))
        {
            return false;
        }

        string sideName = Facings.Name(direction);
        if (!exits.TryGetProperty(sideName, out JsonElement exitEl))
        {
            return false;
        }

        string path = $"$.exits.{sideName}";
        if (exitEl.TryGetProperty("when", out _) && !IsTrue(area, $"{path}.when"))
        {
            string blocked = exitEl.TryGetProperty("blocked_text", out JsonElement blockedEl) && !string.IsNullOrWhiteSpace(blockedEl.GetString())
                ? blockedEl.GetString()!
                : $"the way {sideName} is barred.";
            facts.Add(new RefusedFact(blocked));
            return true;
        }

        Definition targetArea = _rules.Reference(area, $"{path}.area");
        AreaMap targetMap = Map(targetArea);
        int destX;
        int destY;
        Facing destFacing;

        if (exitEl.TryGetProperty("entry", out JsonElement entryEl))
        {
            JsonElement entry = targetArea.Json.GetProperty("entries").GetProperty(entryEl.GetString()!);
            destX = entry.GetProperty("at")[0].GetInt32();
            destY = entry.GetProperty("at")[1].GetInt32();
            Facings.TryParse(entry.GetProperty("facing").GetString()!, out destFacing);
        }
        else
        {
            destFacing = _state.Facing;
            (destX, destY) = direction switch
            {
                Facing.North => (Math.Clamp(_state.X, 0, targetMap.Width - 1), targetMap.Height - 1),
                Facing.South => (Math.Clamp(_state.X, 0, targetMap.Width - 1), 0),
                Facing.West => (targetMap.Width - 1, Math.Clamp(_state.Y, 0, targetMap.Height - 1)),
                _ => (0, Math.Clamp(_state.Y, 0, targetMap.Height - 1)),
            };
        }

        if (_rules.AreaTilemaps.TryGetValue(targetArea, out ResolvedTilemap? targetTilemap)
            && !IsTilemapCellPassable(targetArea, targetTilemap, destX, destY, out TileGlyph? blocker))
        {
            facts.Add(new RefusedFact(blocker is not null
                ? $"the {blocker.Name} blocks passage {sideName} into {targetArea.Name}."
                : $"impassable terrain blocks passage {sideName} into {targetArea.Name}."));
            return true;
        }

        IReadOnlyList<ActiveActor> blockingActors = ActorsAt(targetArea, destX, destY);
        if (blockingActors.Count > 0)
        {
            string verb = blockingActors.Count == 1 ? "blocks" : "block";
            facts.Add(new RefusedFact($"{FormatActorNames(blockingActors)} {verb} the way {sideName} into {targetArea.Name}."));
            return true;
        }

        _state.Area = targetArea;
        _state.X = destX;
        _state.Y = destY;
        _state.Facing = destFacing;
        _state.ElapsedSteps++;
        _state.PendingLootTables.Clear();
        ClearPresentation();
        SnapScheduledActors(targetArea);
        InitializeHostileActors(targetArea, dice);

        if (CellFlag(targetArea, destX, destY, "spinner"))
        {
            _state.Facing = (Facing)(dice.Roll(1, 4) - 1);
        }

        facts.Add(new ArrivedFact(targetArea.Name, destX, destY, _state.Facing));
        CompleteMovementStep(dice, facts);
        return true;
    }
}
