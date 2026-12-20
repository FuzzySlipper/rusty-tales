using RustyTales.Core.Rules;
using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>An interactive cell or wall-face feature available at the party's current cell and facing.</summary>
public sealed record AvailableInteraction(string Label, Facing? Direction, string Command);

/// <summary>What the party can interact with where it stands: <c>interact</c> with the cell ahead, and the sector exits at an area's edge.</summary>
public sealed class Interactions(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>
    /// Lists explicit <c>interact: true</c> cell events and triggers currently reachable
    /// at the party's cell and facing (falling back to an impassable facing cell in
    /// overhead tilemap areas when the current cell has none).
    /// </summary>
    public IReadOnlyList<AvailableInteraction> AvailableInteractions()
    {
        Definition area = State.Area;
        int px = State.X;
        int py = State.Y;
        string facingName = Facings.Name(State.Facing);
        List<AvailableInteraction> list = [];

        CollectInteractions(area, px, py, facingName, forceDirection: null, list);

        if (list.Count == 0 && Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            AreaMap map = runner.Grid.Map(area);
            (int nx, int ny) = map.StepFrom(px, py, State.Facing);
            if (map.Contains(nx, ny)
                && !runner.Grid.IsTilemapCellPassable(area, tilemap, nx, ny, out _)
                && tilemap.AllowsEntry(nx, ny, State.Facing))
            {
                CollectInteractions(area, nx, ny, facingName, forceDirection: State.Facing, list);
            }
        }

        return list;
    }

    private void CollectInteractions(Definition area, int cx, int cy, string facingName, Facing? forceDirection, List<AvailableInteraction> list)
    {
        if (runner.Grid.CellOf(area, cx, cy) is (JsonElement cell, int cellIndex))
        {
            ResolvedCellPrefab? prefab = runner.Prefabs.ResolveCellPrefab(area, cellIndex);
            bool hasCellInteract = cell.TryGetProperty("interact", out JsonElement cellInteract) && cellInteract.GetBoolean()
                && cell.TryGetProperty("event", out _);
            bool hasPrefabInteract = !hasCellInteract && !cell.TryGetProperty("event", out _)
                && prefab is { Visible: true, DefaultInteract: true, DefaultEvent: not null };

            if ((hasCellInteract || hasPrefabInteract)
                && (!cell.TryGetProperty("facing", out JsonElement cellFacing) || cellFacing.GetString() == facingName)
                && (!cell.TryGetProperty("when", out _) || runner.IsTrue(area, $"$.cells[{cellIndex}].when")))
            {
                bool fired = cell.TryGetProperty("once", out JsonElement cellOnce) && cellOnce.GetBoolean()
                    && State.Fired.Contains($"{area.QualifiedId}@{cx},{cy}");
                if (!fired)
                {
                    string label = cell.TryGetProperty("label", out JsonElement labelEl) && !string.IsNullOrWhiteSpace(labelEl.GetString())
                        ? labelEl.GetString()!
                        : !string.IsNullOrWhiteSpace(prefab?.Label)
                            ? prefab!.Label!
                            : "Examine";
                    Facing? dir = forceDirection
                        ?? (cell.TryGetProperty("facing", out JsonElement fEl) && Facings.TryParse(fEl.GetString()!, out Facing parsed)
                            ? parsed
                            : null);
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
                    if (at[0].GetInt32() == cx && at[1].GetInt32() == cy
                        && (!trigger.TryGetProperty("facing", out JsonElement trigFacing) || trigFacing.GetString() == facingName)
                        && (!trigger.TryGetProperty("when", out _) || runner.IsTrue(area, $"$.triggers[{index}].when")))
                    {
                        bool once = !trigger.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
                        if (!once || !State.Fired.Contains($"{area.QualifiedId}@trigger:{index}"))
                        {
                            string label = trigger.TryGetProperty("label", out JsonElement labelEl) && !string.IsNullOrWhiteSpace(labelEl.GetString())
                                ? labelEl.GetString()!
                                : "Interact";
                            Facing? dir = forceDirection
                                ?? (trigger.TryGetProperty("facing", out JsonElement fEl) && Facings.TryParse(fEl.GetString()!, out Facing parsed)
                                    ? parsed
                                    : null);
                            list.Add(new AvailableInteraction(label, dir, dir is Facing d ? $"interact {Facings.Name(d)}" : "interact"));
                        }
                    }
                }

                index++;
            }
        }
    }

    internal void Interact(string? target, DiceRoller dice, List<PlayFact> facts)
    {
        TryInteract(target, dice, facts, quietRefusal: false);
    }

    internal bool TryInteract(string? target, DiceRoller dice, List<PlayFact> facts, bool quietRefusal)
    {
        Facing targetFacing;
        bool explicitDirection = false;
        string? matchedLabel = null;
        if (target is null)
        {
            targetFacing = State.Facing;
        }
        else if (Facings.TryParse(target, out targetFacing))
        {
            explicitDirection = true;
        }
        else
        {
            IReadOnlyList<AvailableInteraction> available = AvailableInteractions();
            AvailableInteraction? matched = MatchAvailableInteraction(available, target);
            if (matched is not null)
            {
                targetFacing = matched.Direction ?? State.Facing;
                explicitDirection = matched.Direction is not null;
                matchedLabel = matched.Label;
            }
            else if (available.Count > 0)
            {
                if (!quietRefusal)
                {
                    string options = string.Join(", ", available.Select(item => $"'{item.Label}'"));
                    facts.Add(new RefusedFact($"there is nothing matching '{target}' to interact with here. Available: {options} (or a direction: {string.Join(", ", Facings.Names)})."));
                }

                return false;
            }
            else
            {
                if (!quietRefusal)
                {
                    facts.Add(new RefusedFact($"'{target}' is not a direction ({string.Join(", ", Facings.Names)}) and there is nothing matching it to interact with here."));
                }

                return false;
            }
        }

        Definition area = State.Area;
        int px = State.X;
        int py = State.Y;
        string facingName = Facings.Name(targetFacing);
        bool activated = TryActivateAt(area, px, py, px, py, facingName, matchedLabel, dice, facts);

        // When a direction was given (or a matched interaction lives on the adjacent facing cell)
        // and the current cell had no matching interaction, fall back to the adjacent cell one step
        // in that direction (so closed/impassable overhead doors, chests, and fixtures can be
        // interacted with from beside them).
        if (!activated && explicitDirection)
        {
            AreaMap map = runner.Grid.Map(area);
            (int nx, int ny) = map.StepFrom(px, py, targetFacing);
            bool hasTilemap = Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? interactTilemap);
            bool wallBlocked = !hasTilemap
                && AreaMap.EffectiveEdge(runner.Grid.EdgeFor(map, px, py, targetFacing), targetFacing) == Edge.Wall;
            if (map.Contains(nx, ny) && hasTilemap && !interactTilemap!.AllowsEntry(nx, ny, targetFacing))
            {
                if (!quietRefusal)
                {
                    facts.Add(new RefusedFact($"the one-way passage cannot be opened from the {Facings.Name(Facings.Opposite(targetFacing))}."));
                }

                return false;
            }

            if (map.Contains(nx, ny) && !wallBlocked)
            {
                activated = TryActivateAt(area, nx, ny, px, py, facingName, matchedLabel, dice, facts);
            }
        }

        if (!activated && !quietRefusal)
        {
            facts.Add(new RefusedFact($"there is nothing to interact with facing {facingName}."));
        }

        return activated;
    }

    private static AvailableInteraction? MatchAvailableInteraction(IReadOnlyList<AvailableInteraction> available, string target)
    {
        if (available.Count == 0 || string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        string query = StripLeadingArticle(target.Trim());
        if (query.Length == 0)
        {
            return null;
        }

        foreach (AvailableInteraction item in available)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(item.Label, query)
                || StringComparer.OrdinalIgnoreCase.Equals(item.Label, target.Trim()))
            {
                return item;
            }
        }

        foreach (AvailableInteraction item in available)
        {
            if (item.Label.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        foreach (AvailableInteraction item in available)
        {
            if (item.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length > 1)
        {
            foreach (AvailableInteraction item in available)
            {
                if (tokens.All(token => item.Label.Contains(token, StringComparison.OrdinalIgnoreCase)))
                {
                    return item;
                }
            }
        }

        return null;
    }

    private static string StripLeadingArticle(string text)
    {
        if (text.StartsWith("the ", StringComparison.OrdinalIgnoreCase))
        {
            return text[4..].TrimStart();
        }

        if (text.StartsWith("an ", StringComparison.OrdinalIgnoreCase))
        {
            return text[3..].TrimStart();
        }

        if (text.StartsWith("a ", StringComparison.OrdinalIgnoreCase))
        {
            return text[2..].TrimStart();
        }

        return text;
    }

    private bool TryActivateAt(Definition area, int cx, int cy, int originX, int originY, string facingName, string? matchedLabel, DiceRoller dice, List<PlayFact> facts)
    {
        bool activated = false;

        if (runner.Grid.CellOf(area, cx, cy) is (JsonElement cell, int cellIndex))
        {
            ResolvedCellPrefab? prefab = runner.Prefabs.ResolveCellPrefab(area, cellIndex);
            bool hasCellInteract = cell.TryGetProperty("interact", out JsonElement cellInteract) && cellInteract.GetBoolean()
                && cell.TryGetProperty("event", out _);
            bool hasPrefabInteract = !hasCellInteract && !cell.TryGetProperty("event", out _)
                && prefab is { Visible: true, DefaultInteract: true, DefaultEvent: not null };

            string cellLabel = cell.TryGetProperty("label", out JsonElement cellLabelEl) && !string.IsNullOrWhiteSpace(cellLabelEl.GetString())
                ? cellLabelEl.GetString()!
                : !string.IsNullOrWhiteSpace(prefab?.Label)
                    ? prefab!.Label!
                    : "Examine";

            if ((hasCellInteract || hasPrefabInteract)
                && (matchedLabel is null || StringComparer.OrdinalIgnoreCase.Equals(cellLabel, matchedLabel))
                && (!cell.TryGetProperty("facing", out JsonElement cellFacing) || cellFacing.GetString() == facingName)
                && (!cell.TryGetProperty("when", out _) || runner.IsTrue(area, $"$.cells[{cellIndex}].when")))
            {
                bool once = cell.TryGetProperty("once", out JsonElement onceEl) && onceEl.GetBoolean();
                string key = $"{area.QualifiedId}@{cx},{cy}";
                if (!once || State.Fired.Add(key))
                {
                    activated = true;
                    Definition evt = hasCellInteract
                        ? Rules.Reference(area, $"$.cells[{cellIndex}].event")
                        : prefab!.DefaultEvent!;
                    (int previousX, int previousY) = (runner.TriggerCellX, runner.TriggerCellY);
                    runner.TriggerCellX = cx;
                    runner.TriggerCellY = cy;
                    try
                    {
                        runner.Chain.Run(evt, dice, facts);
                    }
                    finally
                    {
                        runner.TriggerCellX = previousX;
                        runner.TriggerCellY = previousY;
                    }
                }
            }
        }

        if (!State.Ended && !runner.IsAwaitingInput() && State.Area == area && State.X == originX && State.Y == originY
            && area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            int index = 0;
            foreach (JsonElement trigger in triggers.EnumerateArray())
            {
                if (State.Ended || runner.IsAwaitingInput() || State.Area != area || State.X != originX || State.Y != originY)
                {
                    break;
                }

                if (trigger.TryGetProperty("interact", out JsonElement trigInteract) && trigInteract.GetBoolean())
                {
                    string path = $"$.triggers[{index}]";
                    string trigLabel = trigger.TryGetProperty("label", out JsonElement trigLabelEl) && !string.IsNullOrWhiteSpace(trigLabelEl.GetString())
                        ? trigLabelEl.GetString()!
                        : "Interact";
                    JsonElement at = trigger.GetProperty("at");
                    if (at[0].GetInt32() == cx && at[1].GetInt32() == cy
                        && (matchedLabel is null || StringComparer.OrdinalIgnoreCase.Equals(trigLabel, matchedLabel))
                        && (!trigger.TryGetProperty("facing", out JsonElement trigFacing) || trigFacing.GetString() == facingName)
                        && (!trigger.TryGetProperty("when", out _) || runner.IsTrue(area, $"{path}.when")))
                    {
                        bool once = !trigger.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
                        string triggerKey = $"{area.QualifiedId}@trigger:{index}";
                        if (!once || !State.Fired.Contains(triggerKey))
                        {
                            if (trigger.TryGetProperty("requires_item", out _))
                            {
                                Definition requiredItem = Rules.Reference(area, $"{path}.requires_item");
                                if (!State.CarriedItems.Contains(requiredItem))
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
                                    runner.Puzzles.TryConsumeCarriedItem(requiredItem);
                                }
                            }

                            if (once)
                            {
                                State.Fired.Add(triggerKey);
                            }

                            activated = true;
                            runner.StepEvents.ApplyFloorTrigger(area, trigger, path, dice, facts);
                        }
                    }
                }

                index++;
            }
        }

        return activated;
    }

    internal bool TryCrossSectorExit(Definition area, Facing direction, DiceRoller dice, List<PlayFact> facts)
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
        if (exitEl.TryGetProperty("when", out _) && !runner.IsTrue(area, $"{path}.when"))
        {
            string blocked = exitEl.TryGetProperty("blocked_text", out JsonElement blockedEl) && !string.IsNullOrWhiteSpace(blockedEl.GetString())
                ? blockedEl.GetString()!
                : $"the way {sideName} is barred.";
            facts.Add(new RefusedFact(blocked));
            return true;
        }

        Definition targetArea = Rules.Reference(area, $"{path}.area");
        AreaMap targetMap = runner.Grid.Map(targetArea);
        int destX;
        int destY;
        Facing destFacing;

        string targetEntryName = "";
        if (exitEl.TryGetProperty("entry", out JsonElement entryEl))
        {
            targetEntryName = entryEl.GetString()!;
            JsonElement entry = targetArea.Json.GetProperty("entries").GetProperty(targetEntryName);
            destX = entry.GetProperty("at")[0].GetInt32();
            destY = entry.GetProperty("at")[1].GetInt32();
            Facings.TryParse(entry.GetProperty("facing").GetString()!, out destFacing);
        }
        else
        {
            destFacing = State.Facing;
            (destX, destY) = direction switch
            {
                Facing.North => (Math.Clamp(State.X, 0, targetMap.Width - 1), targetMap.Height - 1),
                Facing.South => (Math.Clamp(State.X, 0, targetMap.Width - 1), 0),
                Facing.West => (targetMap.Width - 1, Math.Clamp(State.Y, 0, targetMap.Height - 1)),
                _ => (0, Math.Clamp(State.Y, 0, targetMap.Height - 1)),
            };
        }

        if (Rules.AreaTilemaps.TryGetValue(targetArea, out ResolvedTilemap? targetTilemap)
            && !runner.Grid.IsTilemapCellPassable(targetArea, targetTilemap, destX, destY, out TileGlyph? blocker))
        {
            facts.Add(new RefusedFact(blocker is not null
                ? $"the {blocker.Name} blocks passage {sideName} into {targetArea.Name}."
                : $"impassable terrain blocks passage {sideName} into {targetArea.Name}."));
            return true;
        }

        List<ActiveActor> blockingActors = runner.Actors.At(targetArea, destX, destY)
            .Where(actor => !actor.Passable)
            .ToList();
        if (blockingActors.Count > 0)
        {
            string verb = blockingActors.Count == 1 ? "blocks" : "block";
            facts.Add(new RefusedFact($"{AreaActors.Names(blockingActors)} {verb} the way {sideName} into {targetArea.Name}."));
            return true;
        }

        if (runner.Board.BlockingAt(targetArea, destX, destY) is BoardObject blockingDestObj)
        {
            facts.Add(new RefusedFact($"{blockingDestObj.Name} blocks passage {sideName} into {targetArea.Name}."));
            return true;
        }

        string sourceAreaId = area.QualifiedId;
        int sourceX = State.X;
        int sourceY = State.Y;
        State.Area = targetArea;
        State.X = destX;
        State.Y = destY;
        State.Facing = destFacing;
        runner.Board.HandleAreaTransition(area, targetArea, destX, destY, facts);
        State.ElapsedSteps++;
        State.PendingLootTables.Clear();
        runner.ClearPresentation();
        runner.Actors.SnapScheduled(targetArea);

        if (runner.Grid.CellFlag(targetArea, destX, destY, "spinner"))
        {
            State.Facing = (Facing)(dice.Roll(1, 4) - 1);
        }

        facts.Add(new ArrivedFact(targetArea.Name, destX, destY, State.Facing));
        runner.SyncTactics(dice, facts);
        runner.RaiseAreaEntered(area.QualifiedId, targetEntryName, dice, facts);
        runner.Grid.CompleteMovementStep(dice, facts, sourceX, sourceY, cause: "sector_exit", sourceAreaId: sourceAreaId);
        return true;
    }
}
