using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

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

        if (CellOf(area, px, py) is (JsonElement cell, int cellIndex)
            && cell.TryGetProperty("interact", out JsonElement cellInteract) && cellInteract.GetBoolean()
            && cell.TryGetProperty("event", out _)
            && (!cell.TryGetProperty("facing", out JsonElement cellFacing) || cellFacing.GetString() == facingName)
            && (!cell.TryGetProperty("when", out _) || IsTrue(area, $"$.cells[{cellIndex}].when")))
        {
            bool fired = cell.TryGetProperty("once", out JsonElement cellOnce) && cellOnce.GetBoolean()
                && _state.Fired.Contains($"{area.QualifiedId}@{px},{py}");
            if (!fired)
            {
                string label = cell.TryGetProperty("label", out JsonElement labelEl) && !string.IsNullOrWhiteSpace(labelEl.GetString())
                    ? labelEl.GetString()!
                    : "Examine";
                Facing? dir = cell.TryGetProperty("facing", out JsonElement fEl) && Facings.TryParse(fEl.GetString()!, out Facing parsed)
                    ? parsed
                    : null;
                list.Add(new AvailableInteraction(label, dir, dir is Facing d ? $"interact {Facings.Name(d)}" : "interact"));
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

    private bool TryInteract(string? direction, DiceRoller dice, List<PlayFact> facts, bool quietRefusal)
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

        if (CellOf(area, px, py) is (JsonElement cell, int cellIndex)
            && cell.TryGetProperty("interact", out JsonElement cellInteract) && cellInteract.GetBoolean()
            && cell.TryGetProperty("event", out _)
            && (!cell.TryGetProperty("facing", out JsonElement cellFacing) || cellFacing.GetString() == facingName)
            && (!cell.TryGetProperty("when", out _) || IsTrue(area, $"$.cells[{cellIndex}].when")))
        {
            bool once = cell.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean();
            string key = $"{area.QualifiedId}@{px},{py}";
            if (!once || _state.Fired.Add(key))
            {
                activated = true;
                RunChain(_rules.Reference(area, $"$.cells[{cellIndex}].event"), dice, facts);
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
                        if (!once || _state.Fired.Add($"{area.QualifiedId}@trigger:{index}"))
                        {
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

        if (ActorAt(targetArea, destX, destY) is ActiveActor blockingActor)
        {
            facts.Add(new RefusedFact($"{blockingActor.Name} blocks the way {sideName} into {targetArea.Name}."));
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

        IReadOnlyList<StrandedCharacter> strandedHere = StrandedHere();
        if (strandedHere.Count > 0)
        {
            facts.Add(new StrandedFact(targetArea.Name, destX, destY, strandedHere.Select(entry => entry.Character.Name).ToList()));
        }

        if (CellFlag(targetArea, destX, destY, "antimagic"))
        {
            DispelAntiMagicConditions(facts);
        }

        AdvanceStep(dice, facts);
        RunPeriodicStepEvents(dice, facts);
        if (!_state.Ended && !IsAwaitingInput() && _state.Area == targetArea && _state.X == destX && _state.Y == destY)
        {
            bool tileStepRan = TriggerTileStepEffects(dice, facts);
            bool floorTriggerRan = !_state.Ended && !IsAwaitingInput() && _state.Area == targetArea && _state.X == destX && _state.Y == destY
                && TriggerAreaFloorTriggers(dice, facts);
            if (!tileStepRan && !floorTriggerRan && !_state.Ended && !IsAwaitingInput() && _state.Area == targetArea && _state.X == destX && _state.Y == destY)
            {
                Trigger(dice, facts);
            }
        }

        return true;
    }
}
