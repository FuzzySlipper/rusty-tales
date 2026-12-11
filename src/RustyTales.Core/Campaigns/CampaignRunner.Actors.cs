using System.Text.Json;
using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>An active named NPC currently present on an area map, with its active schedule slot resolved.</summary>
public sealed record ActiveActor(
    string Id,
    string Name,
    int X,
    int Y,
    Definition Sprite,
    string Movement,
    Definition? Event,
    int Index,
    int HomeX = 0,
    int HomeY = 0,
    int? Radius = null,
    IReadOnlyList<(int X, int Y)>? Waypoints = null,
    int? ChaseRange = null,
    bool ChaseSight = false,
    bool OnContact = false,
    bool HasSchedule = false,
    Definition? Monster = null,
    int Count = 1,
    Definition? Combat = null,
    int? AggroRange = null,
    Definition? OnDefeat = null);

public sealed partial class CampaignRunner
{
    private static readonly Regex BracketTopicPattern = new(@"\[([^\[\]]{1,40})\]", RegexOptions.Compiled);

    /// <summary>Returns all currently active actors in <paramref name="area"/> (or the current area when omitted), resolving any active schedule slot.</summary>
    public IReadOnlyList<ActiveActor> ActorsInArea(Definition? area = null)
    {
        Definition targetArea = area ?? _state.Area;
        if (!targetArea.Json.TryGetProperty("actors", out JsonElement actorsEl))
        {
            return [];
        }

        List<ActiveActor> list = [];
        int index = 0;
        foreach (JsonElement actor in actorsEl.EnumerateArray())
        {
            string path = $"$.actors[{index}]";
            if (actor.TryGetProperty("when", out _) && !IsTrue(targetArea, $"{path}.when"))
            {
                index++;
                continue;
            }

            bool hasSchedule = actor.TryGetProperty("schedule", out JsonElement scheduleEl);
            JsonElement? activeSlot = null;
            string? activeSlotPath = null;
            if (hasSchedule)
            {
                int slotIndex = 0;
                foreach (JsonElement slot in scheduleEl.EnumerateArray())
                {
                    string slotPath = $"{path}.schedule[{slotIndex}]";
                    if (IsTrue(targetArea, $"{slotPath}.when"))
                    {
                        activeSlot = slot;
                        activeSlotPath = slotPath;
                        break;
                    }

                    slotIndex++;
                }
            }

            if (activeSlot is JsonElement matchedSlot
                && matchedSlot.TryGetProperty("present", out JsonElement presentEl)
                && !presentEl.GetBoolean())
            {
                index++;
                continue;
            }

            string id = actor.GetProperty("id").GetString()!;
            string name = actor.GetProperty("name").GetString()!;

            Definition? monster = actor.TryGetProperty("monster", out _)
                ? _rules.Reference(targetArea, $"{path}.monster")
                : null;
            if (monster is not null && _state.ActorCombatantOf(targetArea, id)?.Defeated == true)
            {
                index++;
                continue;
            }

            int count = actor.TryGetProperty("count", out JsonElement countEl) ? countEl.GetInt32() : 1;
            Definition? combat = actor.TryGetProperty("combat", out _)
                ? _rules.Reference(targetArea, $"{path}.combat")
                : null;
            int? aggroRange = actor.TryGetProperty("aggro_range", out JsonElement aggroEl)
                ? aggroEl.GetInt32()
                : null;
            Definition? onDefeat = actor.TryGetProperty("on_defeat", out _)
                ? _rules.Reference(targetArea, $"{path}.on_defeat")
                : null;

            JsonElement homeAt = activeSlot is JsonElement slotForAt && slotForAt.TryGetProperty("at", out JsonElement slotAt)
                ? slotAt
                : actor.GetProperty("at");
            int homeX = homeAt[0].GetInt32();
            int homeY = homeAt[1].GetInt32();
            (int x, int y) = _state.ActorPositionOf(targetArea, id, homeX, homeY);

            Definition sprite = activeSlot is JsonElement slotForSprite && slotForSprite.TryGetProperty("sprite", out _)
                ? _rules.Reference(targetArea, $"{activeSlotPath}.sprite")
                : _rules.Reference(targetArea, $"{path}.sprite");

            string movement = activeSlot is JsonElement slotForMove && slotForMove.TryGetProperty("movement", out JsonElement slotMoveEl)
                ? slotMoveEl.GetString()!
                : actor.TryGetProperty("movement", out JsonElement moveEl)
                    ? moveEl.GetString()!
                    : "still";

            int? radius = activeSlot is JsonElement slotForRadius && slotForRadius.TryGetProperty("radius", out JsonElement slotRadiusEl)
                ? slotRadiusEl.GetInt32()
                : actor.TryGetProperty("radius", out JsonElement radiusEl)
                    ? radiusEl.GetInt32()
                    : null;

            IReadOnlyList<(int X, int Y)> waypoints = activeSlot is JsonElement slotForWp && slotForWp.TryGetProperty("waypoints", out JsonElement slotWpEl)
                ? ReadWaypoints(slotWpEl)
                : actor.TryGetProperty("waypoints", out JsonElement baseWpEl)
                    ? ReadWaypoints(baseWpEl)
                    : [];

            int? chaseRange = activeSlot is JsonElement slotForChase && slotForChase.TryGetProperty("chase_range", out JsonElement slotChaseEl)
                ? slotChaseEl.GetInt32()
                : actor.TryGetProperty("chase_range", out JsonElement chaseEl)
                    ? chaseEl.GetInt32()
                    : null;

            bool chaseSight = activeSlot is JsonElement slotForSight && slotForSight.TryGetProperty("chase_sight", out JsonElement slotSightEl)
                ? slotSightEl.GetBoolean()
                : actor.TryGetProperty("chase_sight", out JsonElement sightEl) && sightEl.GetBoolean();

            bool onContact = activeSlot is JsonElement slotForContact && slotForContact.TryGetProperty("on_contact", out JsonElement slotContactEl)
                ? slotContactEl.GetBoolean()
                : actor.TryGetProperty("on_contact", out JsonElement contactEl) && contactEl.GetBoolean();

            Definition? evt = null;
            if (activeSlot is JsonElement slotForEvt && slotForEvt.TryGetProperty("event", out _))
            {
                evt = _rules.Reference(targetArea, $"{activeSlotPath}.event");
            }
            else if (activeSlot is JsonElement slotForScene && slotForScene.TryGetProperty("scene", out _))
            {
                evt = _rules.Reference(targetArea, $"{activeSlotPath}.scene");
            }
            else if (actor.TryGetProperty("event", out _))
            {
                evt = _rules.Reference(targetArea, $"{path}.event");
            }
            else if (actor.TryGetProperty("scene", out _))
            {
                evt = _rules.Reference(targetArea, $"{path}.scene");
            }

            list.Add(new ActiveActor(
                id,
                name,
                x,
                y,
                sprite,
                movement,
                evt,
                index,
                homeX,
                homeY,
                radius,
                waypoints,
                chaseRange,
                chaseSight,
                onContact,
                hasSchedule,
                monster,
                count,
                combat,
                aggroRange,
                onDefeat));
            index++;
        }

        return list;
    }

    private static IReadOnlyList<(int X, int Y)> ReadWaypoints(JsonElement waypointsEl)
    {
        List<(int X, int Y)> points = new(waypointsEl.GetArrayLength());
        foreach (JsonElement point in waypointsEl.EnumerateArray())
        {
            points.Add((point[0].GetInt32(), point[1].GetInt32()));
        }

        return points;
    }

    /// <summary>
    /// How many distinct actors may share one map cell in <paramref name="area"/>: the
    /// number of slots in its slot layout (<c>cell_slots</c>, else the campaign's), or 1.
    /// </summary>
    public int MaxActorsPerCell(Definition? area = null) =>
        Domains.Tactics.SlotLayout.For(_rules, area ?? _state.Area, _state.Campaign).Slots.Count;

    private sealed class CellOccupancy
    {
        private readonly Dictionary<(int X, int Y), int> _counts = [];
        private readonly (int X, int Y) _partyCell;
        private readonly int _maxPerCell;

        public CellOccupancy((int X, int Y) partyCell, int maxPerCell)
        {
            _partyCell = partyCell;
            _maxPerCell = Math.Max(1, maxPerCell);
        }

        public bool IsBlocked(int x, int y)
        {
            if ((x, y) == _partyCell)
            {
                return true;
            }

            return _counts.TryGetValue((x, y), out int count) && count >= _maxPerCell;
        }

        public void Add(int x, int y)
        {
            _counts[(x, y)] = _counts.GetValueOrDefault((x, y)) + 1;
        }

        public void Remove(int x, int y)
        {
            if (_counts.TryGetValue((x, y), out int count))
            {
                if (count <= 1)
                {
                    _counts.Remove((x, y));
                }
                else
                {
                    _counts[(x, y)] = count - 1;
                }
            }
        }

        public void Move((int X, int Y) from, (int X, int Y) to)
        {
            Remove(from.X, from.Y);
            Add(to.X, to.Y);
        }

        public HashSet<GridCell> BlockedCells(GridCell exceptStart)
        {
            HashSet<GridCell> blocked = [];
            GridCell party = new(_partyCell.X, _partyCell.Y);
            if (party != exceptStart)
            {
                blocked.Add(party);
            }

            foreach (((int ox, int oy), int count) in _counts)
            {
                if (count >= _maxPerCell && (ox != exceptStart.X || oy != exceptStart.Y))
                {
                    blocked.Add(new GridCell(ox, oy));
                }
            }

            return blocked;
        }
    }

    /// <summary>
    /// Snaps every actor declaring a <c>schedule</c> in <paramref name="area"/> directly to its
    /// currently active slot's anchor cell upon area entry, avoiding any off-screen simulation.
    /// Non-scheduled actors (such as parked vehicles placed by <c>move_actor</c>) are left untouched.
    /// </summary>
    internal void SnapScheduledActors(Definition area)
    {
        IReadOnlyList<ActiveActor> actors = ActorsInArea(area);
        if (actors.Count == 0)
        {
            return;
        }

        AreaMap map = Map(area);
        CellOccupancy taken = new((_state.X, _state.Y), MaxActorsPerCell(area));
        foreach (ActiveActor actor in actors)
        {
            if (!actor.HasSchedule)
            {
                taken.Add(actor.X, actor.Y);
            }
        }

        foreach (ActiveActor actor in actors)
        {
            if (!actor.HasSchedule)
            {
                continue;
            }

            (int tx, int ty) = (actor.HomeX, actor.HomeY);
            if (taken.IsBlocked(tx, ty))
            {
                foreach (Facing dir in Enum.GetValues<Facing>())
                {
                    Edge edge = EdgeFor(map, tx, ty, dir);
                    if (AreaMap.EffectiveEdge(edge, dir) != Edge.Open)
                    {
                        continue;
                    }

                    (int nx, int ny) = map.StepFrom(tx, ty, dir);
                    if (map.Contains(nx, ny) && !taken.IsBlocked(nx, ny))
                    {
                        (tx, ty) = (nx, ny);
                        break;
                    }
                }
            }

            _state.SetActorPosition(area, actor.Id, tx, ty);
            _state.SetActorStation(area, actor.Id, actor.HomeX, actor.HomeY);
            taken.Add(tx, ty);
            if (actor.Movement == "patrol")
            {
                _state.SetActorWaypoint(area, actor.Id, 0);
            }
        }
    }

    /// <summary>Returns active actors adjacent to the party in the current area, along with the facing direction toward each.</summary>
    public IReadOnlyList<(ActiveActor Actor, Facing Direction)> AdjacentActors()
    {
        IReadOnlyList<ActiveActor> actors = ActorsInArea();
        if (actors.Count == 0)
        {
            return [];
        }

        AreaMap map = Map(_state.Area);
        List<(ActiveActor Actor, Facing Direction)> nearby = [];
        foreach (Facing dir in Enum.GetValues<Facing>())
        {
            (int nx, int ny) = map.StepFrom(_state.X, _state.Y, dir);
            if (!map.Contains(nx, ny))
            {
                continue;
            }

            foreach (ActiveActor actor in actors)
            {
                if (actor.X == nx && actor.Y == ny)
                {
                    nearby.Add((actor, dir));
                }
            }
        }

        return nearby;
    }

    /// <summary>Returns all active actors currently occupying <c>(x, y)</c> in <paramref name="area"/> in deterministic order.</summary>
    public IReadOnlyList<ActiveActor> ActorsAt(Definition area, int x, int y)
    {
        List<ActiveActor>? matches = null;
        foreach (ActiveActor actor in ActorsInArea(area))
        {
            if (actor.X == x && actor.Y == y)
            {
                matches ??= [];
                matches.Add(actor);
            }
        }

        return matches is null ? [] : matches;
    }

    /// <summary>Returns all active actors currently occupying <c>(x, y)</c> in the current area in deterministic order.</summary>
    public IReadOnlyList<ActiveActor> ActorsAt(int x, int y) => ActorsAt(_state.Area, x, y);

    private static string FormatActorNames(IReadOnlyList<ActiveActor> actors)
    {
        if (actors.Count == 1)
        {
            return actors[0].Name;
        }

        if (actors.Count == 2)
        {
            return $"{actors[0].Name} and {actors[1].Name}";
        }

        return $"{string.Join(", ", actors.Take(actors.Count - 1).Select(a => a.Name))}, and {actors[^1].Name}";
    }

    /// <summary>
    /// Advances actors in the current area by up to one step (schedule transitions,
    /// bounded wandering, waypoint patrols, and party-chasing threats), then triggers
    /// any <c>on_contact</c> actor that is now orthogonally adjacent to the party.
    /// Returns <see langword="true"/> when a contact event ran.
    /// </summary>
    private bool AdvanceActors(DiceRoller dice, List<PlayFact> facts)
    {
        IReadOnlyList<ActiveActor> actors = ActorsInArea();
        if (actors.Count == 0)
        {
            return false;
        }

        AreaMap map = Map(_state.Area);
        _rules.AreaTilemaps.TryGetValue(_state.Area, out ResolvedTilemap? tilemap);
        ActorGrid grid = new(this, _state.Area, map, tilemap);
        CellOccupancy occupied = new((_state.X, _state.Y), MaxActorsPerCell(_state.Area));
        foreach (ActiveActor actor in actors)
        {
            occupied.Add(actor.X, actor.Y);
        }

        bool hasHostileActors = false;
        foreach (ActiveActor actor in actors)
        {
            if (actor.Monster is not null)
            {
                hasHostileActors = true;
                continue;
            }

            if (actor.HasSchedule && (actor.X, actor.Y) == (actor.HomeX, actor.HomeY))
            {
                _state.SetActorStation(_state.Area, actor.Id, actor.HomeX, actor.HomeY);
            }

            (int nx, int ny)? step = actor.Movement switch
            {
                "still" when actor.HasSchedule && (actor.X, actor.Y) != (actor.HomeX, actor.HomeY) =>
                    StepActorToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied),
                "wander" => StepWanderingActor(actor, map, tilemap, grid, occupied, dice),
                "patrol" => StepPatrollingActor(actor, grid, occupied),
                "chase" => StepChasingActor(actor, map, grid, occupied),
                _ => null,
            };

            if (step is (int targetX, int targetY) && !occupied.IsBlocked(targetX, targetY))
            {
                occupied.Move((actor.X, actor.Y), (targetX, targetY));
                _state.SetActorPosition(_state.Area, actor.Id, targetX, targetY);
                if (actor.HasSchedule && (targetX, targetY) == (actor.HomeX, actor.HomeY))
                {
                    _state.SetActorStation(_state.Area, actor.Id, actor.HomeX, actor.HomeY);
                }
            }
        }

        if (hasHostileActors && !_state.Ended && !IsAwaitingInput())
        {
            AdvanceHostileActors(grid, map, tilemap, occupied, provokedActorIds: [], allowNonAggroMovement: true, dice, facts);
        }

        if (_state.Ended || IsAwaitingInput())
        {
            return false;
        }

        foreach ((ActiveActor nearby, Facing dir) in AdjacentActors())
        {
            if (nearby.OnContact && nearby.Event is not null && CanActorCrossEdge(_state.Area, map, nearby.X, nearby.Y, Facings.Turn(dir, 2)))
            {
                RunChain(nearby.Event, dice, facts);
                EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
                SyncWeightedTriggers(_state.Area, dice, facts);
                return true;
            }
        }

        SyncWeightedTriggers(_state.Area, dice, facts);
        return false;
    }

    private (int X, int Y)? StepWanderingActor(
        ActiveActor actor,
        AreaMap map,
        ResolvedTilemap? tilemap,
        ActorGrid grid,
        CellOccupancy occupied,
        DiceRoller dice)
    {
        if (actor.HasSchedule)
        {
            bool settledAtHome = _state.ActorStationOf(_state.Area, actor.Id) == (actor.HomeX, actor.HomeY);
            if (!settledAtHome)
            {
                if ((actor.X, actor.Y) == (actor.HomeX, actor.HomeY))
                {
                    _state.SetActorStation(_state.Area, actor.Id, actor.HomeX, actor.HomeY);
                }
                else
                {
                    _state.ClearActorStation(_state.Area, actor.Id);
                    return StepActorToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied);
                }
            }
        }

        if (actor.Radius is int maxRadius
            && Manhattan(actor.X, actor.Y, actor.HomeX, actor.HomeY) > maxRadius)
        {
            return StepActorToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied);
        }

        // Roll 1..5: 5 stays put, 1..4 attempts N/E/S/W.
        int choice = (int)dice.Roll(1, 5);
        if (choice == 5)
        {
            return null;
        }

        Facing dir = (Facing)(choice - 1);
        Edge edge = map.EdgeOf(actor.X, actor.Y, dir);
        if (edge != Edge.Open)
        {
            return null;
        }

        (int nx, int ny) = map.StepFrom(actor.X, actor.Y, dir);
        if (!map.Contains(nx, ny) || occupied.IsBlocked(nx, ny))
        {
            return null;
        }

        if (actor.Radius is int radius && Manhattan(nx, ny, actor.HomeX, actor.HomeY) > radius)
        {
            return null;
        }

        // Never step onto doors, tile on_step triggers/exits, or authored cell events so wandering actors do not block exits or triggers.
        if (tilemap is not null && (tilemap.HasDoorTile(nx, ny) || HasTileStepTrigger(tilemap, nx, ny)))
        {
            return null;
        }

        if (CellOf(_state.Area, nx, ny) is (JsonElement cell, _) && cell.TryGetProperty("event", out _))
        {
            return null;
        }

        return (nx, ny);
    }

    private (int X, int Y)? StepPatrollingActor(
        ActiveActor actor,
        ActorGrid grid,
        CellOccupancy occupied)
    {
        IReadOnlyList<(int X, int Y)> waypoints = actor.Waypoints ?? [];
        if (waypoints.Count == 0)
        {
            return null;
        }

        int wpIndex = _state.ActorWaypointOf(_state.Area, actor.Id) % waypoints.Count;
        if ((actor.X, actor.Y) == waypoints[wpIndex])
        {
            wpIndex = (wpIndex + 1) % waypoints.Count;
            _state.SetActorWaypoint(_state.Area, actor.Id, wpIndex);
        }

        (int X, int Y) goal = waypoints[wpIndex];
        (int X, int Y)? next = StepActorToward(grid, (actor.X, actor.Y), [goal], occupied);
        if (next is (int nx, int ny) && (nx, ny) == goal)
        {
            _state.SetActorWaypoint(_state.Area, actor.Id, (wpIndex + 1) % waypoints.Count);
        }

        return next;
    }

    private (int X, int Y)? StepChasingActor(
        ActiveActor actor,
        AreaMap map,
        ActorGrid grid,
        CellOccupancy occupied)
    {
        if (CanContactParty(_state.Area, map, actor.X, actor.Y))
        {
            return null;
        }

        int dist = Manhattan(actor.X, actor.Y, _state.X, _state.Y);
        bool inRange = actor.ChaseRange is null || dist <= actor.ChaseRange.Value;
        bool hasSight = !actor.ChaseSight
            || World.InSight(GridWorld.Point(_state.Area, actor.X, actor.Y), GridWorld.Point(_state.Area, _state.X, _state.Y));
        if (inRange && hasSight)
        {
            List<(int X, int Y)> adjacentToParty = [];
            foreach (Facing dir in Enum.GetValues<Facing>())
            {
                (int ax, int ay) = map.StepFrom(_state.X, _state.Y, dir);
                if (map.Contains(ax, ay)
                    && !occupied.IsBlocked(ax, ay)
                    && CanActorCrossEdge(_state.Area, map, ax, ay, Facings.Turn(dir, 2)))
                {
                    adjacentToParty.Add((ax, ay));
                }
            }

            if (adjacentToParty.Count > 0)
            {
                return StepActorToward(grid, (actor.X, actor.Y), adjacentToParty, occupied);
            }

            return null;
        }

        if (actor.HasSchedule && (actor.X, actor.Y) != (actor.HomeX, actor.HomeY))
        {
            return StepActorToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied);
        }

        return null;
    }

    private bool CanContactParty(Definition area, AreaMap map, int actorX, int actorY)
    {
        foreach (Facing dir in Enum.GetValues<Facing>())
        {
            (int nx, int ny) = map.StepFrom(actorX, actorY, dir);
            if (nx == _state.X && ny == _state.Y && CanActorCrossEdge(area, map, actorX, actorY, dir))
            {
                return true;
            }
        }

        return false;
    }

    private bool CanActorCrossEdge(Definition area, AreaMap map, int fromX, int fromY, Facing dir)
    {
        Edge raw = EdgeFor(map, fromX, fromY, dir);
        Edge effective = AreaMap.EffectiveEdge(raw, dir);
        if (effective == Edge.Open)
        {
            return true;
        }

        return effective == Edge.Door && !IsDoorLockedForActor(area, fromX, fromY, dir);
    }

    private static (int X, int Y)? StepActorToward(
        ActorGrid grid,
        (int X, int Y) from,
        IReadOnlyList<(int X, int Y)> goals,
        CellOccupancy occupied)
    {
        if (goals.Count == 0)
        {
            return null;
        }

        GridCell start = new(from.X, from.Y);
        HashSet<GridCell> blocked = occupied.BlockedCells(start);

        List<GridCell> goalCells = [];
        foreach ((int gx, int gy) in goals)
        {
            GridCell cell = new(gx, gy);
            if (!blocked.Contains(cell) && grid.Contains(cell))
            {
                goalCells.Add(cell);
            }
        }

        if (goalCells.Count == 0)
        {
            return null;
        }

        Dictionary<GridCell, int> costs = GridSearch.CostsToGoals(grid, goalCells, blocked);
        if (!costs.TryGetValue(start, out int currentCost) || currentCost == 0)
        {
            return null;
        }

        GridCell? best = null;
        int bestCost = currentCost;
        foreach (GridCell neighbour in GridSearch.Neighbours(grid, start))
        {
            if (!blocked.Contains(neighbour)
                && grid.CanStep(start, neighbour)
                && costs.TryGetValue(neighbour, out int nextCost)
                && nextCost < bestCost)
            {
                bestCost = nextCost;
                best = neighbour;
            }
        }

        return best is GridCell step ? (step.X, step.Y) : null;
    }

    private static int Manhattan(int x1, int y1, int x2, int y2) => Math.Abs(x1 - x2) + Math.Abs(y1 - y2);

    private bool IsDoorLockedForActor(Definition area, int x, int y, Facing facing)
    {
        if (!area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            return false;
        }

        AreaEdge canonical = new AreaEdge(x, y, facing).Canonical;
        string key = _state.EdgeKey(area, canonical);
        if (_state.OpenedDoors.Contains(key))
        {
            return false;
        }

        foreach (JsonElement door in doors.EnumerateArray())
        {
            JsonElement at = door.GetProperty("at");
            Facing doorFacing = Enum.Parse<Facing>(door.GetProperty("facing").GetString()!, ignoreCase: true);
            if (new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), doorFacing).Canonical == canonical)
            {
                return !door.TryGetProperty("locked", out JsonElement lockedEl) || lockedEl.GetBoolean();
            }
        }

        return false;
    }

    /// <summary>The grid actors and sight move over in <paramref name="area"/>: its edges, open doors and sight-blocking cells, as they are now.</summary>
    internal IGridTopology SightGrid(Definition area)
    {
        _rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        return new ActorGrid(this, area, Map(area), tilemap);
    }

    private sealed class ActorGrid(CampaignRunner runner, Definition area, AreaMap map, ResolvedTilemap? tilemap) : IGridTopology
    {
        public int Width => map.Width;

        public int Height => map.Height;

        public bool AllowsDiagonal => false;

        public bool Contains(GridCell cell) => map.Contains(cell);

        public CellTraits TraitsAt(GridCell cell)
        {
            if (!map.Contains(cell))
            {
                return new CellTraits(Passable: false, MoveCost: 1, BlocksSight: true, IsDoor: false);
            }

            bool blocksSight = runner.DoesCellBlockSight(area, tilemap, cell.X, cell.Y);
            return new CellTraits(Passable: true, MoveCost: 1, BlocksSight: blocksSight, IsDoor: false);
        }

        public bool CanStep(GridCell from, GridCell to)
        {
            if (!map.Contains(from) || !map.Contains(to))
            {
                return false;
            }

            int dx = to.X - from.X;
            int dy = to.Y - from.Y;
            Facing? facing = (dx, dy) switch
            {
                (0, -1) => Facing.North,
                (1, 0) => Facing.East,
                (0, 1) => Facing.South,
                (-1, 0) => Facing.West,
                _ => null,
            };
            if (facing is not Facing dir)
            {
                return false;
            }

            return runner.CanActorCrossEdge(area, map, from.X, from.Y, dir);
        }

        public bool BlocksSightBetween(GridCell from, GridCell to)
        {
            if (!map.Contains(from) || !map.Contains(to))
            {
                return true;
            }

            int dx = to.X - from.X;
            int dy = to.Y - from.Y;
            Facing? facing = (dx, dy) switch
            {
                (0, -1) => Facing.North,
                (1, 0) => Facing.East,
                (0, 1) => Facing.South,
                (-1, 0) => Facing.West,
                _ => null,
            };
            if (facing is not Facing dir)
            {
                return true;
            }

            return AreaMap.EffectiveEdge(runner.EdgeFor(map, from.X, from.Y, dir), dir) != Edge.Open;
        }
    }

    private static bool HasTileStepTrigger(ResolvedTilemap tilemap, int x, int y)
    {
        if (!tilemap.Tileset.HasStepEffects)
        {
            return false;
        }

        for (int i = 0; i < tilemap.Layers.Count; i++)
        {
            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame >= 0
                && tilemap.Tileset.Tiles.TryGetValue(tile.Glyph, out TileGlyph? glyph)
                && glyph.OnStepPath is not null)
            {
                return true;
            }
        }

        return false;
    }

    private void Talk(string? target, DiceRoller dice, List<PlayFact> facts)
    {
        IReadOnlyList<(ActiveActor Actor, Facing Direction)> adjacent = AdjacentActors();

        if (string.IsNullOrWhiteSpace(target))
        {
            if (adjacent.Count == 0)
            {
                facts.Add(new RefusedFact("there is no one adjacent to talk to."));
                return;
            }

            if (adjacent.Count == 1)
            {
                BeginTalk(adjacent[0].Actor, adjacent[0].Direction, dice, facts);
                return;
            }

            List<(ActiveActor Actor, Facing Direction)> facingActors = adjacent
                .Where(entry => entry.Direction == _state.Facing)
                .ToList();
            if (facingActors.Count > 0)
            {
                List<(ActiveActor Actor, Facing Direction)> facingTalkable = facingActors
                    .Where(entry => entry.Actor.Event is not null)
                    .ToList();
                if (facingTalkable.Count == 1)
                {
                    BeginTalk(facingTalkable[0].Actor, facingTalkable[0].Direction, dice, facts);
                    return;
                }

                if (facingTalkable.Count > 1)
                {
                    string facingOptions = string.Join(", ", facingTalkable.Select(entry => $"{entry.Actor.Name} [{entry.Actor.Id}]"));
                    facts.Add(new RefusedFact($"several people are {Facings.Name(_state.Facing)}: {facingOptions}. Use `talk <name>`."));
                    return;
                }

                BeginTalk(facingActors[0].Actor, facingActors[0].Direction, dice, facts);
                return;
            }

            string options = string.Join(", ", adjacent.Select(entry => $"{entry.Actor.Name} ({Facings.Name(entry.Direction)})"));
            facts.Add(new RefusedFact($"several people are nearby: {options}. Use `talk <direction>` or `talk <name>`."));
            return;
        }

        string trimmed = target.Trim();
        if (trimmed.StartsWith("to ", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[3..].TrimStart();
        }

        trimmed = StripLeadingArticles(trimmed);
        if (Facings.TryParse(trimmed.ToLowerInvariant(), out Facing requestedDir))
        {
            List<(ActiveActor Actor, Facing Direction)> inDirection = adjacent
                .Where(entry => entry.Direction == requestedDir)
                .ToList();
            if (inDirection.Count == 0)
            {
                facts.Add(new RefusedFact($"there is no one {Facings.Name(requestedDir)} to talk to."));
                return;
            }

            List<(ActiveActor Actor, Facing Direction)> talkableInDir = inDirection
                .Where(entry => entry.Actor.Event is not null)
                .ToList();
            if (talkableInDir.Count == 1)
            {
                BeginTalk(talkableInDir[0].Actor, requestedDir, dice, facts);
                return;
            }

            if (talkableInDir.Count > 1)
            {
                string dirOptions = string.Join(", ", talkableInDir.Select(entry => $"{entry.Actor.Name} [{entry.Actor.Id}]"));
                facts.Add(new RefusedFact($"several people are {Facings.Name(requestedDir)}: {dirOptions}. Use `talk <name>`."));
                return;
            }

            BeginTalk(inDirection[0].Actor, requestedDir, dice, facts);
            return;
        }

        if (FindMatchingAdjacentActor(adjacent, trimmed) is (ActiveActor matchedActor, Facing matchedDir))
        {
            BeginTalk(matchedActor, matchedDir, dice, facts);
            return;
        }

        foreach (ActiveActor actor in ActorsInArea())
        {
            if (MatchesActorName(trimmed, actor.Id, actor.Name))
            {
                facts.Add(new RefusedFact($"{actor.Name} is too far away; move adjacent to talk."));
                return;
            }
        }

        facts.Add(new RefusedFact($"there is no one named '{trimmed}' nearby."));
    }

    private void BeginTalk(ActiveActor actor, Facing direction, DiceRoller dice, List<PlayFact> facts)
    {
        _state.Facing = direction;
        if (actor.Event is null)
        {
            facts.Add(new RefusedFact($"{actor.Name} is hostile and will not parley; use `attack 1 {actor.Id}`, `shoot`, `cast`, or `quick` to fight."));
            return;
        }

        RunChain(actor.Event, dice, facts);
    }

    /// <summary>Returns the current keyword/topic ask prompt and available starter/discovered chips, or null.</summary>
    public AskFact? AskPrompt()
    {
        if (_state.PendingAsk is not Definition ask)
        {
            return null;
        }

        string text = ask.Json.GetProperty("text").GetString()!;
        string? speaker = ask.Json.TryGetProperty("speaker", out JsonElement spk) ? spk.GetString() : null;
        return new AskFact(text, speaker, AvailableAskTopics(ask));
    }

    private List<string> AvailableAskTopics(Definition ask)
    {
        List<string> topics = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        if (ask.Json.TryGetProperty("suggested", out JsonElement suggested))
        {
            foreach (JsonElement item in suggested.EnumerateArray())
            {
                string kw = item.GetString()!.Trim();
                if (kw.Length > 0 && seen.Add(kw))
                {
                    topics.Add(kw);
                }
            }
        }

        foreach (string discovered in _state.DiscoveredAskKeywords)
        {
            if (seen.Add(discovered))
            {
                topics.Add(discovered);
            }
        }

        return topics;
    }

    private void OpenAsk(Definition ask, List<PlayFact> facts)
    {
        _state.PendingAsk = ask;
        _state.DiscoveredAskKeywords.Clear();
        string text = ask.Json.GetProperty("text").GetString()!;
        DiscoverKeywordsFromText(ask, text);
        facts.Add(AskPrompt()!);
    }

    private void AskTopic(string rawKeyword, DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingAsk is not Definition ask)
        {
            facts.Add(new RefusedFact("you are not in a conversation right now. Use `talk <name|dir>` first, then `ask <topic>`."));
            return;
        }

        string query = NormalizeKeyword(rawKeyword);
        if (query.Length == 0)
        {
            facts.Add(new RefusedFact("ask what? Use `ask <topic>` or `bye`."));
            return;
        }

        if (string.Equals(query, "bye", StringComparison.OrdinalIgnoreCase))
        {
            LeaveAsk(dice, facts);
            return;
        }

        JsonElement topicsEl = ask.Json.GetProperty("topics");
        JsonElement? matchedTopic = null;
        int matchedIndex = -1;
        for (int i = 0; i < topicsEl.GetArrayLength(); i++)
        {
            JsonElement topic = topicsEl[i];
            if (topic.TryGetProperty("when", out _) && !IsTrue(ask, $"$.topics[{i}].when"))
            {
                continue;
            }

            bool keywordMatch = false;
            foreach (JsonElement kw in topic.GetProperty("keywords").EnumerateArray())
            {
                if (string.Equals(NormalizeKeyword(kw.GetString()!), query, StringComparison.OrdinalIgnoreCase))
                {
                    keywordMatch = true;
                    break;
                }
            }

            if (keywordMatch)
            {
                matchedTopic = topic;
                matchedIndex = i;
                break;
            }
        }

        Definition areaBefore = _state.Area;
        int factStart = facts.Count;
        bool exitAfter = false;
        Definition? nextEvent = null;

        if (matchedTopic is JsonElement matched)
        {
            exitAfter = matched.TryGetProperty("exit", out JsonElement exitEl) && exitEl.GetBoolean();
            if (matched.TryGetProperty("text", out JsonElement replyEl))
            {
                string reply = replyEl.GetString()!;
                facts.Add(new TextFact(reply));
                DiscoverKeywordsFromText(ask, reply);
            }

            if (matched.TryGetProperty("unlocks", out JsonElement unlocksEl))
            {
                foreach (JsonElement kw in unlocksEl.EnumerateArray())
                {
                    AddDiscoveredKeyword(kw.GetString()!);
                }
            }

            if (matched.TryGetProperty("next", out _))
            {
                nextEvent = _rules.Reference(ask, $"$.topics[{matchedIndex}].next");
            }
        }
        else
        {
            string fallback = ask.Json.TryGetProperty("default_text", out JsonElement defText)
                ? defText.GetString()!
                : "I know nothing of that.";
            facts.Add(new TextFact(fallback));
            DiscoverKeywordsFromText(ask, fallback);
            if (ask.Json.TryGetProperty("default_next", out _))
            {
                nextEvent = _rules.Reference(ask, "$.default_next");
            }
        }

        if (exitAfter)
        {
            _state.PendingAsk = null;
            _state.DiscoveredAskKeywords.Clear();
            if (nextEvent is not null)
            {
                RunChain(nextEvent, dice, facts);
            }

            return;
        }

        if (nextEvent is not null)
        {
            _state.PendingAsk = null;
            RunChain(nextEvent, dice, facts);
            if (!_state.Ended && !IsAwaitingInput() && _state.Area == areaBefore)
            {
                for (int i = factStart; i < facts.Count; i++)
                {
                    if (facts[i] is TextFact tf)
                    {
                        DiscoverKeywordsFromText(ask, tf.Text);
                    }
                }

                _state.PendingAsk = ask;
            }
            else if (_state.PendingAsk is null)
            {
                _state.DiscoveredAskKeywords.Clear();
            }
        }
    }

    private void LeaveAsk(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingAsk is not Definition ask)
        {
            facts.Add(new RefusedFact("you are not in a conversation right now. Use `talk <name|dir>` first, then `ask <topic>`."));
            return;
        }

        _state.PendingAsk = null;
        _state.DiscoveredAskKeywords.Clear();

        if (ask.Json.TryGetProperty("bye_text", out JsonElement byeText))
        {
            facts.Add(new TextFact(byeText.GetString()!));
        }
        else
        {
            facts.Add(new TextFact("Farewell."));
        }

        if (ask.Json.TryGetProperty("bye_next", out _))
        {
            RunChain(_rules.Reference(ask, "$.bye_next"), dice, facts);
        }
    }

    private void DiscoverKeywordsFromText(Definition ask, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        // Build lookup of canonical primary keyword for every declared topic keyword/alias.
        Dictionary<string, string> canonical = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement topic in ask.Json.GetProperty("topics").EnumerateArray())
        {
            JsonElement kws = topic.GetProperty("keywords");
            if (kws.GetArrayLength() == 0)
            {
                continue;
            }

            string primary = kws[0].GetString()!.Trim();
            foreach (JsonElement kw in kws.EnumerateArray())
            {
                string key = NormalizeKeyword(kw.GetString()!);
                if (key.Length > 0 && !canonical.ContainsKey(key))
                {
                    canonical[key] = primary;
                }
            }
        }

        // 1. Explicit [bracketed] highlights unlock immediately (normalized to primary if matching a topic).
        foreach (Match match in BracketTopicPattern.Matches(text))
        {
            string raw = NormalizeKeyword(match.Groups[1].Value);
            if (raw.Length == 0)
            {
                continue;
            }

            AddDiscoveredKeyword(canonical.TryGetValue(raw, out string? primary) ? primary : raw);
        }

        // 2. Whole-word mentions of any topic keyword/alias unlock its primary keyword.
        foreach ((string kw, string primary) in canonical)
        {
            if (ContainsWholePhrase(text, kw))
            {
                AddDiscoveredKeyword(primary);
            }
        }
    }

    private void AddDiscoveredKeyword(string keyword)
    {
        string trimmed = keyword.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        if (!_state.DiscoveredAskKeywords.Any(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            _state.DiscoveredAskKeywords.Add(trimmed);
        }
    }

    private static string NormalizeKeyword(string text)
    {
        return text.Trim().Trim('.', ',', '!', '?', ':', ';', '"', '\'', '[', ']');
    }

    private static bool ContainsWholePhrase(string text, string phrase)
    {
        int start = 0;
        while ((start = text.IndexOf(phrase, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = start == 0 || !char.IsLetterOrDigit(text[start - 1]);
            int end = start + phrase.Length;
            bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            start = end;
        }

        return false;
    }

    /// <summary>Passes <paramref name="count"/> grid turns in a turn-based area (<c>tick [n]</c>): each moves the area's actors as a party step does.</summary>
    private void TickSimulation(int count, DiceRoller dice, List<PlayFact> facts)
    {
        int steps = Math.Clamp(count, 1, 100);
        for (int i = 0; i < steps; i++)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            AdvanceActors(dice, facts);
        }
    }
}
