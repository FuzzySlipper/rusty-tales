using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>An NPC present on an area map now, with its active schedule slot resolved.</summary>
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
    int AwarenessRadius = 8,
    Definition? OnWitness = null,
    string? RoamingPartyId = null,
    string? Faction = null,
    bool IsHostile = false,
    bool Passable = false,
    string BehaviorState = "default",
    int ActsEveryTurns = 1,
    int TurnsUntilAct = 1,
    IReadOnlyList<string>? Tags = null,
    string? HomeAreaId = null);

/// <summary>
/// An area's NPC actors (<see cref="ActorsDomain"/>) over the runner: who is
/// present and where, their steps (schedules, wandering, patrols, chasing),
/// <c>on_contact</c>, <c>talk</c>, <c>tick</c> and <c>move_actor</c>.
/// </summary>
public sealed partial class AreaActors(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private ActorPlaces Places => ActorsDomain.StateOf(State.Domains);

    private Dictionary<string, List<(Definition HomeArea, int ActorIndex)>>? _incomingByArea;
    private readonly HashSet<string> _resolvingActors = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="area"/> declares an actor <paramref name="actorId"/>.</summary>
    internal static bool Declares(Definition area, string actorId) =>
        area.Json.TryGetProperty("actors", out JsonElement actors)
        && actors.EnumerateArray().Any(actor => actor.GetProperty("id").GetString() == actorId);

    /// <summary>Returns the owning continuous 3D pose of an active <c>area.actors</c> NPC (matching targeting and emissions).</summary>
    public (double X, double Y, double Z) ResolveContinuousPose(Definition area, ActiveActor actor) =>
        Systemic.CoreTargetHelpers.ResolveActorWorldPose(runner, area, actor.Id, actor.X, actor.Y);

    /// <summary>
    /// Whether <paramref name="actorId"/> can legitimately appear in <paramref name="area"/>:
    /// either declared there or scheduled there from another area's <c>schedule</c>.
    /// </summary>
    internal static bool CanAppearIn(RuleSet rules, Definition area, string actorId)
    {
        if (Declares(area, actorId))
        {
            return true;
        }

        foreach (Definition otherArea in rules.OfType(DefinitionTypes.Area))
        {
            if (otherArea == area || !otherArea.Json.TryGetProperty("actors", out JsonElement actors))
            {
                continue;
            }

            int actorIdx = 0;
            foreach (JsonElement actor in actors.EnumerateArray())
            {
                if (actor.GetProperty("id").GetString() == actorId && actor.TryGetProperty("schedule", out JsonElement schedule))
                {
                    int slotIdx = 0;
                    foreach (JsonElement _ in schedule.EnumerateArray())
                    {
                        if (rules.References.TryGetValue((otherArea, $"$.actors[{actorIdx}].schedule[{slotIdx}].area"), out Definition? target)
                            && target == area)
                        {
                            return true;
                        }

                        slotIdx++;
                    }
                }

                actorIdx++;
            }
        }

        return false;
    }

    private Dictionary<string, List<(Definition HomeArea, int ActorIndex)>> IncomingByArea()
    {
        if (_incomingByArea is not null)
        {
            return _incomingByArea;
        }

        Dictionary<string, List<(Definition HomeArea, int ActorIndex)>> incoming = new(StringComparer.Ordinal);
        foreach (Definition homeArea in runner.Rules.OfType(DefinitionTypes.Area).OrderBy(a => a.QualifiedId, StringComparer.Ordinal))
        {
            if (!homeArea.Json.TryGetProperty("actors", out JsonElement actors))
            {
                continue;
            }

            int actorIdx = 0;
            foreach (JsonElement actor in actors.EnumerateArray())
            {
                if (actor.TryGetProperty("schedule", out JsonElement schedule))
                {
                    HashSet<string>? seenTargets = null;
                    int slotIdx = 0;
                    foreach (JsonElement _ in schedule.EnumerateArray())
                    {
                        if (runner.Rules.References.TryGetValue((homeArea, $"$.actors[{actorIdx}].schedule[{slotIdx}].area"), out Definition? target)
                            && target != homeArea)
                        {
                            seenTargets ??= new HashSet<string>(StringComparer.Ordinal);
                            if (seenTargets.Add(target.QualifiedId))
                            {
                                if (!incoming.TryGetValue(target.QualifiedId, out List<(Definition, int)>? list))
                                {
                                    list = [];
                                    incoming[target.QualifiedId] = list;
                                }

                                list.Add((homeArea, actorIdx));
                            }
                        }

                        slotIdx++;
                    }
                }

                actorIdx++;
            }
        }

        _incomingByArea = incoming;
        return incoming;
    }

    /// <summary>The actors present in <paramref name="area"/> (or the current area), with any active schedule slot resolved.</summary>
    public IReadOnlyList<ActiveActor> InArea(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        List<ActiveActor> list = [];
        if (targetArea.Json.TryGetProperty("actors", out JsonElement actorsEl))
        {
            int index = 0;
            foreach (JsonElement actor in actorsEl.EnumerateArray())
            {
                if (Present(targetArea, targetArea, actor, index) is ActiveActor present)
                {
                    list.Add(present);
                }

                index++;
            }
        }

        if (IncomingByArea().TryGetValue(targetArea.QualifiedId, out List<(Definition HomeArea, int ActorIndex)>? incoming))
        {
            foreach ((Definition homeArea, int actorIndex) in incoming)
            {
                JsonElement actor = homeArea.Json.GetProperty("actors")[actorIndex];
                if (Present(homeArea, targetArea, actor, actorIndex) is ActiveActor present)
                {
                    list.Add(present);
                }
            }
        }

        list.AddRange(ActiveRoamingActorsInArea(targetArea));
        return list;
    }

    private ActiveActor? Present(Definition homeArea, Definition requestedArea, JsonElement actor, int index)
    {
        string actorKey = $"{homeArea.QualifiedId}#{index}";
        if (!_resolvingActors.Add(actorKey))
        {
            return null;
        }

        try
        {
            return PresentCore(homeArea, requestedArea, actor, index);
        }
        finally
        {
            _resolvingActors.Remove(actorKey);
        }
    }

    private ActiveActor? PresentCore(Definition homeArea, Definition requestedArea, JsonElement actor, int index)
    {
        string path = $"$.actors[{index}]";
        if (actor.TryGetProperty("when", out _) && !runner.IsTrue(homeArea, $"{path}.when"))
        {
            return null;
        }

        bool hasSchedule = actor.TryGetProperty("schedule", out JsonElement scheduleEl);
        JsonElement? activeSlot = null;
        string? slotPath = null;
        if (hasSchedule)
        {
            int slotIndex = 0;
            foreach (JsonElement slot in scheduleEl.EnumerateArray())
            {
                if (runner.IsTrue(homeArea, $"{path}.schedule[{slotIndex}].when"))
                {
                    activeSlot = slot;
                    slotPath = $"{path}.schedule[{slotIndex}]";
                    break;
                }

                slotIndex++;
            }
        }

        if (activeSlot is JsonElement matched && matched.TryGetProperty("present", out JsonElement presentEl) && !presentEl.GetBoolean())
        {
            return null;
        }

        Definition effectiveArea = activeSlot is JsonElement areaSlot && areaSlot.TryGetProperty("area", out _)
            ? runner.Rules.Reference(homeArea, $"{slotPath}.area")
            : homeArea;
        if (effectiveArea != requestedArea)
        {
            return null;
        }

        // A field of the active slot, else the actor's own.
        bool Field(string name, out JsonElement value, out string at)
        {
            if (activeSlot is JsonElement slot && slot.TryGetProperty(name, out value))
            {
                at = $"{slotPath}.{name}";
                return true;
            }

            at = $"{path}.{name}";
            return actor.TryGetProperty(name, out value);
        }

        string id = actor.GetProperty("id").GetString()!;
        int homeX;
        int homeY;
        if (activeSlot is JsonElement slotWithAnchor && slotWithAnchor.TryGetProperty("at", out JsonElement slotAt))
        {
            (homeX, homeY) = (slotAt[0].GetInt32(), slotAt[1].GetInt32());
        }
        else if (activeSlot is JsonElement slotWithEntry && slotWithEntry.TryGetProperty("entry", out JsonElement entryEl))
        {
            JsonElement entryAt = effectiveArea.Json.GetProperty("entries").GetProperty(entryEl.GetString()!).GetProperty("at");
            (homeX, homeY) = (entryAt[0].GetInt32(), entryAt[1].GetInt32());
        }
        else
        {
            JsonElement baseAt = actor.GetProperty("at");
            (homeX, homeY) = (baseAt[0].GetInt32(), baseAt[1].GetInt32());
        }

        (int x, int y) = Places.PositionOf(effectiveArea, id, (homeX, homeY));
        string initialState = actor.TryGetProperty("initial_state", out JsonElement initStEl)
            && initStEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(initStEl.GetString())
                ? initStEl.GetString()!
                : "default";
        string behaviorState = Places.BehaviorStateOf(effectiveArea, id) ?? initialState;

        Field("sprite", out _, out string spritePath);
        Definition sprite = runner.Rules.Reference(homeArea, spritePath);
        if (actor.TryGetProperty("state_sprites", out JsonElement stateSprites)
            && stateSprites.ValueKind == JsonValueKind.Object
            && stateSprites.TryGetProperty(behaviorState, out _)
            && runner.Rules.References.TryGetValue((homeArea, $"{path}.state_sprites.{behaviorState}"), out Definition? stateSprite))
        {
            sprite = stateSprite;
        }

        if (Places.SpriteOverrideOf(effectiveArea, id) is string spriteOverrideId
            && (runner.Rules.Find(DefinitionTypes.Asset, spriteOverrideId, out _)
                ?? runner.Rules.OfType(DefinitionTypes.Asset).FirstOrDefault(a => string.Equals(a.Id, spriteOverrideId, StringComparison.OrdinalIgnoreCase))) is Definition overrideSprite)
        {
            sprite = overrideSprite;
        }

        int baseActsEvery = actor.TryGetProperty("acts_every_turns", out JsonElement aetEl) && aetEl.ValueKind == JsonValueKind.Number
            ? Math.Max(1, aetEl.GetInt32())
            : 1;
        int actsEveryTurns = Places.ActsEveryOf(effectiveArea, id) ?? baseActsEvery;
        int turnsUntilAct = Places.TurnCountdownOf(effectiveArea, id) ?? actsEveryTurns;

        string movement = Field("movement", out JsonElement moveEl, out _) ? moveEl.GetString()! : "still";
        int? radius = Field("radius", out JsonElement radiusEl, out _) ? radiusEl.GetInt32() : null;
        IReadOnlyList<(int X, int Y)> waypoints = Field("waypoints", out JsonElement waypointsEl, out _) ? ReadWaypoints(waypointsEl) : [];
        int? chaseRange = Field("chase_range", out JsonElement chaseEl, out _) ? chaseEl.GetInt32() : null;
        bool chaseSight = Field("chase_sight", out JsonElement sightEl, out _) && sightEl.GetBoolean();
        bool onContact = Field("on_contact", out JsonElement contactEl, out _) && contactEl.GetBoolean();

        int awarenessRadius = Field("awareness_radius", out JsonElement awareEl, out _) ? Math.Max(0, awareEl.GetInt32()) : 8;
        Definition? onWitness = actor.TryGetProperty("on_witness", out _) ? runner.Rules.Reference(homeArea, $"{path}.on_witness") : null;

        // A slot's event or scene wins over the actor's own.
        Definition? evt = null;
        if (activeSlot is JsonElement slotForEvent && (slotForEvent.TryGetProperty("event", out _) || slotForEvent.TryGetProperty("scene", out _)))
        {
            evt = runner.Rules.Reference(homeArea, slotForEvent.TryGetProperty("event", out _) ? $"{slotPath}.event" : $"{slotPath}.scene");
        }
        else if (actor.TryGetProperty("event", out _) || actor.TryGetProperty("scene", out _))
        {
            evt = runner.Rules.Reference(homeArea, actor.TryGetProperty("event", out _) ? $"{path}.event" : $"{path}.scene");
        }

        string? actorFaction = actor.TryGetProperty("owner", out JsonElement ownerEl)
            && ownerEl.ValueKind == JsonValueKind.String
            && ownerEl.GetString()!.StartsWith("faction:", StringComparison.OrdinalIgnoreCase)
            ? ownerEl.GetString()![8..]
            : null;

        IReadOnlyList<string> effectiveTags = ResolveActorTags(homeArea, actor, id);

        return new ActiveActor(
            id,
            actor.GetProperty("name").GetString()!,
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
            awarenessRadius,
            onWitness,
            Faction: actorFaction,
            BehaviorState: behaviorState,
            ActsEveryTurns: actsEveryTurns,
            TurnsUntilAct: turnsUntilAct,
            Tags: effectiveTags,
            HomeAreaId: homeArea.QualifiedId);
    }

    private Definition? CanonicalTagArea(Definition area, string actorId)
    {
        if (area.Json.TryGetProperty("actors", out JsonElement localActors) && localActors.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement actor in localActors.EnumerateArray())
            {
                if (string.Equals(actor.GetProperty("id").GetString(), actorId, StringComparison.Ordinal))
                {
                    return area;
                }
            }
        }

        if (IncomingByArea().TryGetValue(area.QualifiedId, out List<(Definition HomeArea, int ActorIndex)>? incoming))
        {
            foreach ((Definition homeArea, int actorIndex) in incoming)
            {
                JsonElement actor = homeArea.Json.GetProperty("actors")[actorIndex];
                if (string.Equals(actor.GetProperty("id").GetString(), actorId, StringComparison.Ordinal))
                {
                    return homeArea;
                }
            }
        }

        return null;
    }

    private IReadOnlyList<string> ResolveActorTags(Definition homeArea, JsonElement actorJson, string actorId)
    {
        if (Places.TagsOf(homeArea, actorId) is HashSet<string> runtimeTags)
        {
            return runtimeTags.Order(StringComparer.Ordinal).ToList();
        }

        if (actorJson.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
        {
            return tagsEl.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                .Select(e => e.GetString()!.Trim())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
        }

        return [];
    }

    internal IReadOnlyList<string> TagsOf(Definition area, string actorId)
    {
        Definition? canonical = CanonicalTagArea(area, actorId);
        if (canonical is null)
        {
            ActiveActor? active = InArea(area).FirstOrDefault(a => string.Equals(a.Id, actorId, StringComparison.Ordinal));
            return active?.Tags ?? [];
        }

        if (Places.TagsOf(canonical, actorId) is HashSet<string> runtimeTags)
        {
            return runtimeTags.Order(StringComparer.Ordinal).ToList();
        }

        if (canonical.Json.TryGetProperty("actors", out JsonElement actors) && actors.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement actor in actors.EnumerateArray())
            {
                if (string.Equals(actor.GetProperty("id").GetString(), actorId, StringComparison.Ordinal))
                {
                    return ResolveActorTags(canonical, actor, actorId);
                }
            }
        }

        return [];
    }

    internal bool HasTag(Definition area, string actorId, string tag) =>
        TagsOf(area, actorId).Contains(tag, StringComparer.OrdinalIgnoreCase);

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
    public int MaxPerCell(Definition? area = null) =>
        Tactics.SlotLayout.For(runner.Rules, area ?? State.Area, State.Campaign).Slots.Count;

    private sealed class CellOccupancy((int X, int Y) partyCell, int maxPerCell, HashSet<(int X, int Y)>? blockedCells = null)
    {
        private readonly Dictionary<(int X, int Y), int> _counts = [];
        private readonly int _maxPerCell = Math.Max(1, maxPerCell);

        public bool IsBlocked(int x, int y) =>
            (x, y) == partyCell
            || (blockedCells is not null && blockedCells.Contains((x, y)))
            || (_counts.TryGetValue((x, y), out int count) && count >= _maxPerCell);

        public void Add(int x, int y) => _counts[(x, y)] = _counts.GetValueOrDefault((x, y)) + 1;

        public void Move((int X, int Y) from, (int X, int Y) to)
        {
            if (_counts.TryGetValue(from, out int count))
            {
                if (count <= 1)
                {
                    _counts.Remove(from);
                }
                else
                {
                    _counts[from] = count - 1;
                }
            }

            Add(to.X, to.Y);
        }

        public HashSet<GridCell> BlockedCells(GridCell exceptStart)
        {
            HashSet<GridCell> blocked = [];
            GridCell party = new(partyCell.X, partyCell.Y);
            if (party != exceptStart)
            {
                blocked.Add(party);
            }

            if (blockedCells is not null)
            {
                foreach ((int bx, int by) in blockedCells)
                {
                    if (bx != exceptStart.X || by != exceptStart.Y)
                    {
                        blocked.Add(new GridCell(bx, by));
                    }
                }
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
    internal void SnapScheduled(Definition area)
    {
        IReadOnlyList<ActiveActor> actors = InArea(area);
        if (actors.Count == 0)
        {
            return;
        }

        AreaMap map = runner.Grid.Map(area);
        CellOccupancy taken = new((State.X, State.Y), MaxPerCell(area), runner.Board.BlockingCells(area));
        foreach (ActiveActor actor in actors.Where(actor => !actor.HasSchedule))
        {
            taken.Add(actor.X, actor.Y);
        }

        foreach (ActiveActor actor in actors.Where(actor => actor.HasSchedule))
        {
            (int tx, int ty) = (actor.HomeX, actor.HomeY);
            if (taken.IsBlocked(tx, ty))
            {
                foreach (Facing dir in Enum.GetValues<Facing>())
                {
                    Edge edge = runner.Grid.EdgeFor(map, tx, ty, dir);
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

            Places.SetPosition(area, actor.Id, tx, ty);
            Places.SetStation(area, actor.Id, actor.HomeX, actor.HomeY);
            taken.Add(tx, ty);
            if (actor.Movement == "patrol")
            {
                Places.SetWaypoint(area, actor.Id, 0);
            }
        }
    }

    /// <summary>The actors orthogonally beside the party in the current area, with the direction toward each.</summary>
    public IReadOnlyList<(ActiveActor Actor, Facing Direction)> Adjacent()
    {
        IReadOnlyList<ActiveActor> actors = InArea();
        if (actors.Count == 0)
        {
            return [];
        }

        AreaMap map = runner.Grid.Map(State.Area);
        List<(ActiveActor Actor, Facing Direction)> nearby = [];
        foreach (Facing dir in Enum.GetValues<Facing>())
        {
            (int nx, int ny) = map.StepFrom(State.X, State.Y, dir);
            if (map.Contains(nx, ny))
            {
                nearby.AddRange(actors.Where(actor => actor.X == nx && actor.Y == ny).Select(actor => (actor, dir)));
            }
        }

        return nearby;
    }

    /// <summary>
    /// Resolves <paramref name="actorId"/>'s active location for campaign expressions.
    /// When <paramref name="areaFilter"/> is <c>""</c>, checks <paramref name="currentArea"/>;
    /// when non-empty, checks the area matching that ID or qualified ID; when <see langword="null"/>,
    /// checks <paramref name="currentArea"/> first and then all campaign areas in deterministic order.
    /// Returns <see langword="null"/> when the actor is absent or sleeping.
    /// </summary>
    public (string AreaId, int X, int Y)? LocateForExpression(string actorId, string? areaFilter, Definition? currentArea = null)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return null;
        }

        Definition activeArea = currentArea ?? State.Area;
        if (areaFilter is not null)
        {
            Definition? area = areaFilter.Length == 0
                ? activeArea
                : runner.Rules.OfType(DefinitionTypes.Area)
                    .FirstOrDefault(a => string.Equals(a.Id, areaFilter, StringComparison.Ordinal)
                        || string.Equals(a.QualifiedId, areaFilter, StringComparison.Ordinal));
            if (area is null)
            {
                return null;
            }

            ActiveActor? found = InArea(area).FirstOrDefault(a => string.Equals(a.Id, actorId, StringComparison.Ordinal));
            return found is null ? null : (area.Id, found.X, found.Y);
        }

        ActiveActor? here = InArea(activeArea).FirstOrDefault(a => string.Equals(a.Id, actorId, StringComparison.Ordinal));
        if (here is not null)
        {
            return (activeArea.Id, here.X, here.Y);
        }

        foreach (Definition area in runner.Rules.OfType(DefinitionTypes.Area).OrderBy(a => a.QualifiedId, StringComparer.Ordinal))
        {
            if (area == activeArea)
            {
                continue;
            }

            ActiveActor? found = InArea(area).FirstOrDefault(a => string.Equals(a.Id, actorId, StringComparison.Ordinal));
            if (found is not null)
            {
                return (area.Id, found.X, found.Y);
            }
        }

        return null;
    }

    /// <summary>
    /// Returns every currently present, aware actor in <paramref name="area"/> that perceives cell
    /// (<paramref name="x"/>, <paramref name="y"/>) within <paramref name="radius"/> (bounded by each
    /// actor's own <see cref="ActiveActor.AwarenessRadius"/>) and, when <paramref name="requireLos"/>
    /// is true, with unobstructed line of sight via <see cref="ISpatialWorld.InSight"/>.
    /// </summary>
    public IReadOnlyList<ActiveActor> WitnessesAt(Definition area, int x, int y, int radius, bool requireLos = true)
    {
        if (radius <= 0)
        {
            return [];
        }

        List<ActiveActor> result = [];
        foreach (ActiveActor actor in InArea(area))
        {
            if (actor.AwarenessRadius <= 0)
            {
                continue;
            }

            int effectiveRadius = Math.Min(radius, actor.AwarenessRadius);
            if (Distance(actor.X, actor.Y, x, y) > effectiveRadius)
            {
                continue;
            }

            if (requireLos && (actor.X != x || actor.Y != y)
                && !runner.World.InSight(GridWorld.Point(area, actor.X, actor.Y), GridWorld.Point(area, x, y)))
            {
                continue;
            }

            result.Add(actor);
        }

        return result;
    }

    /// <summary>Whether <paramref name="actorId"/> is currently present and aware in <paramref name="area"/> with unobstructed line of sight to the party.</summary>
    public bool IsInSightOfParty(Definition area, string actorId)
    {
        ActiveActor? actor = InArea(area).FirstOrDefault(a => string.Equals(a.Id, actorId, StringComparison.Ordinal));
        if (actor is null || actor.AwarenessRadius <= 0)
        {
            return false;
        }

        if (actor.X == State.X && actor.Y == State.Y)
        {
            return true;
        }

        return runner.World.InSight(GridWorld.Point(area, actor.X, actor.Y), GridWorld.Point(area, State.X, State.Y));
    }

    /// <summary>Runs an <c>observe</c> event: resolves witnesses, emits <see cref="FaultFact"/>, updates witness memory, fires witness/observed/unseen chains.</summary>
    internal Definition? RunObserve(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        string faultKind = json.GetProperty("fault").GetString()!;
        string owner = json.TryGetProperty("owner", out JsonElement ownerEl) && ownerEl.ValueKind == JsonValueKind.String ? ownerEl.GetString()! : "none";
        string? subjectActor = json.TryGetProperty("actor", out JsonElement actorEl) && actorEl.ValueKind == JsonValueKind.String ? actorEl.GetString() : null;
        int radius = json.TryGetProperty("radius", out JsonElement radEl) ? Math.Max(0, radEl.GetInt32()) : 8;
        bool requireLos = !json.TryGetProperty("los", out JsonElement losEl) || losEl.GetBoolean();
        (int x, int y) = json.TryGetProperty("at", out JsonElement atEl)
            ? (atEl[0].GetInt32(), atEl[1].GetInt32())
            : (State.X, State.Y);
        string? witnessState = json.TryGetProperty("witness_state", out JsonElement wsEl) && wsEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(wsEl.GetString())
            ? wsEl.GetString()
            : null;

        IReadOnlyList<ActiveActor> witnesses = WitnessesAt(State.Area, x, y, radius, requireLos);
        List<string> witnessIds = witnesses.Select(w => w.Id).ToList();
        facts.Add(new FaultFact(faultKind, State.Area.QualifiedId, x, y, owner, subjectActor, witnessIds));

        if (witnesses.Count > 0)
        {
            Places.Faults.Add(new FaultRecord(faultKind, State.Area.QualifiedId, x, y, owner, subjectActor, witnessIds));
            if (witnessState is not null)
            {
                foreach (ActiveActor witness in witnesses)
                {
                    Places.IncrementMemory(witness.Id, witnessState, 1m);
                }

                if (AreaObjects.IsOwnedByOther(owner))
                {
                    Places.IncrementMemory(owner, witnessState, 1m);
                }
            }

            foreach (ActiveActor witness in witnesses)
            {
                if (witness.OnWitness is not null)
                {
                    runner.Chain.Run(witness.OnWitness, dice, facts);
                }
            }

            if (runner.Rules.References.TryGetValue((evt, "$.on_observed"), out Definition? onObserved))
            {
                runner.Chain.Run(onObserved, dice, facts);
            }
        }
        else if (runner.Rules.References.TryGetValue((evt, "$.on_unseen"), out Definition? onUnseen))
        {
            runner.Chain.Run(onUnseen, dice, facts);
        }

        return runner.Chain.Next(evt, "$.next");
    }

    /// <summary>Runs a <c>set_actor_state</c> event: persists one per-actor or per-faction memory key.</summary>
    internal Definition? RunSetActorState(Definition evt)
    {
        JsonElement json = evt.Json;
        string actor = json.GetProperty("actor").GetString()!;
        string key = json.GetProperty("key").GetString()!;
        Evaluator evaluator = new(runner.Rules, null);
        RustyTales.Kernel.Expressions.Value value = CampaignRunner.Located(evt, "$.value", () =>
            evaluator.Evaluate(runner.Rules.Expression(evt, "$.value"), runner.Operations.Scope()));
        Places.SetMemory(actor, key, value);
        return runner.Chain.Next(evt, "$.next");
    }

    /// <summary>Emits a <see cref="FaultFact"/> for an automatic world fault (theft, pickpocketing, attack/kill) and runs any witnessing actors' <c>on_witness</c> chains.</summary>
    internal void EmitAutomaticFault(string faultKind, Definition area, int x, int y, string owner, string? subjectActorId, List<PlayFact> facts, DiceRoller? dice = null)
    {
        IReadOnlyList<ActiveActor> witnesses = WitnessesAt(area, x, y, radius: 8, requireLos: true);
        List<string> witnessIds = witnesses.Select(w => w.Id).ToList();
        facts.Add(new FaultFact(faultKind, area.QualifiedId, x, y, owner, subjectActorId, witnessIds));
        if (witnesses.Count > 0)
        {
            Places.Faults.Add(new FaultRecord(faultKind, area.QualifiedId, x, y, owner, subjectActorId, witnessIds));
            if (dice is not null)
            {
                foreach (ActiveActor witness in witnesses)
                {
                    if (witness.OnWitness is not null)
                    {
                        runner.Chain.Run(witness.OnWitness, dice, facts);
                    }
                }
            }
        }
    }

    /// <summary>The actors in (<paramref name="x"/>, <paramref name="y"/>) of <paramref name="area"/>, in authored order.</summary>
    public IReadOnlyList<ActiveActor> At(Definition area, int x, int y) => [.. InArea(area).Where(actor => actor.X == x && actor.Y == y)];

    /// <summary>The actors in (<paramref name="x"/>, <paramref name="y"/>) of the current area, in authored order.</summary>
    public IReadOnlyList<ActiveActor> At(int x, int y) => At(State.Area, x, y);

    /// <summary>"A", "A and B" or "A, B, and C".</summary>
    internal static string Names(IReadOnlyList<ActiveActor> actors)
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

    /// <summary>The Manhattan distance between two cells.</summary>
    internal static int Distance(int x1, int y1, int x2, int y2) => Math.Abs(x1 - x2) + Math.Abs(y1 - y2);

    private static (string Scope, string Id) ActorTurnKey(ActiveActor actor) =>
        (actor.RoamingPartyId is not null ? $"roaming:{actor.RoamingPartyId}" : actor.HomeAreaId ?? string.Empty, actor.Id);

    private static Dictionary<(string Scope, string Id), ActiveActor> IndexByTurnKey(IReadOnlyList<ActiveActor> actors)
    {
        Dictionary<(string Scope, string Id), ActiveActor> map = new(actors.Count);
        foreach (ActiveActor actor in actors)
        {
            map.TryAdd(ActorTurnKey(actor), actor);
        }

        return map;
    }

    private CellOccupancy BuildOccupancy(Definition area, IReadOnlyList<ActiveActor> actors)
    {
        (int px, int py) = area == State.Area ? (State.X, State.Y) : (-1, -1);
        CellOccupancy occupied = new((px, py), MaxPerCell(area), runner.Board.BlockingCells(area));
        foreach (ActiveActor actor in actors)
        {
            (int ax, int ay) = Places.PositionOf(area, actor.Id, (actor.HomeX, actor.HomeY));
            occupied.Add(ax, ay);
        }

        return occupied;
    }

    /// <summary>
    /// Moves the current area's actors by up to one step each (schedule transitions,
    /// bounded wandering, waypoint patrols, party-chasing, and <c>actor.turn</c> handlers),
    /// then runs the event of any <c>on_contact</c> actor now orthogonally beside the party.
    /// Returns <see langword="true"/> when a contact event ran.
    /// </summary>
    internal bool Step(DiceRoller dice, List<PlayFact> facts)
    {
        bool autoAdvanceRoaming = !State.Campaign.Json.TryGetProperty("roaming_auto_advance", out JsonElement autoEl)
            || autoEl.ValueKind != JsonValueKind.False;
        if (autoAdvanceRoaming)
        {
            AdvanceRoamingParties(1, dice, facts);
            if (State.Ended || runner.IsAwaitingInput())
            {
                return true;
            }
        }

        Definition startArea = State.Area;
        IReadOnlyList<ActiveActor> actors = InArea(startArea);
        if (actors.Count == 0)
        {
            return false;
        }

        AreaMap map = runner.Grid.Map(startArea);
        runner.Rules.AreaTilemaps.TryGetValue(startArea, out ResolvedTilemap? tilemap);
        AreaGrid grid = new(runner, startArea);
        List<(string Scope, string Id)> turnOrder = actors.Select(ActorTurnKey).ToList();
        Dictionary<(string Scope, string Id), ActiveActor> liveByKey = IndexByTurnKey(actors);
        CellOccupancy occupied = BuildOccupancy(startArea, actors);

        foreach ((string Scope, string Id) turnKey in turnOrder)
        {
            if (State.Ended || runner.IsAwaitingInput() || State.Area != startArea)
            {
                return false;
            }

            if (!liveByKey.TryGetValue(turnKey, out ActiveActor? actor))
            {
                continue;
            }

            string actorId = actor.Id;

            if (actor.ActsEveryTurns > 1)
            {
                int countdown = Places.TurnCountdownOf(startArea, actor.Id) ?? actor.ActsEveryTurns;
                if (countdown > 1)
                {
                    Places.SetTurnCountdown(startArea, actor.Id, countdown - 1);
                    continue;
                }

                Places.SetTurnCountdown(startArea, actor.Id, actor.ActsEveryTurns);
            }

            (int curX, int curY) = Places.PositionOf(startArea, actor.Id, (actor.HomeX, actor.HomeY));
            string curState = Places.BehaviorStateOf(startArea, actor.Id) ?? actor.BehaviorState;
            ActiveActor liveActor = actor with { X = curX, Y = curY, BehaviorState = curState };

            if (liveActor.HasSchedule && (curX, curY) == (liveActor.HomeX, liveActor.HomeY))
            {
                Places.SetStation(startArea, liveActor.Id, liveActor.HomeX, liveActor.HomeY);
            }

            (int partyXBefore, int partyYBefore) = (State.X, State.Y);
            runner.RaiseActorTurn(liveActor, dice, facts);
            if (State.Ended || runner.IsAwaitingInput() || State.Area != startArea)
            {
                return false;
            }

            IReadOnlyList<ActiveActor> postTurnActors = InArea(startArea);
            liveByKey = IndexByTurnKey(postTurnActors);
            (int afterX, int afterY) = Places.PositionOf(startArea, liveActor.Id, (liveActor.HomeX, liveActor.HomeY));
            bool movedByHook = (afterX, afterY) != (curX, curY);
            if (movedByHook || liveActor.Movement == "script" || (State.X, State.Y) != (partyXBefore, partyYBefore))
            {
                occupied = BuildOccupancy(startArea, postTurnActors);
            }

            if (!liveByKey.TryGetValue(turnKey, out ActiveActor? postHookActor))
            {
                occupied = BuildOccupancy(startArea, postTurnActors);
                continue;
            }

            if (movedByHook || postHookActor.Movement == "script")
            {
                continue;
            }

            liveActor = postHookActor with { X = afterX, Y = afterY, BehaviorState = Places.BehaviorStateOf(startArea, actorId) ?? postHookActor.BehaviorState };

            (int nx, int ny)? step = liveActor.Movement switch
            {
                "still" when liveActor.HasSchedule && (curX, curY) != (liveActor.HomeX, liveActor.HomeY) =>
                    StepToward(grid, (curX, curY), [(liveActor.HomeX, liveActor.HomeY)], occupied),
                "wander" => StepWandering(liveActor, map, tilemap, grid, occupied, dice),
                "patrol" => StepPatrolling(liveActor, grid, occupied),
                "chase" => StepChasing(liveActor, map, grid, occupied),
                _ => null,
            };

            if (step is (int targetX, int targetY) && !occupied.IsBlocked(targetX, targetY))
            {
                occupied.Move((curX, curY), (targetX, targetY));
                Places.SetPosition(startArea, liveActor.Id, targetX, targetY);
                if (liveActor.HasSchedule && (targetX, targetY) == (liveActor.HomeX, liveActor.HomeY))
                {
                    Places.SetStation(startArea, liveActor.Id, liveActor.HomeX, liveActor.HomeY);
                }

                if ((targetX, targetY) != (curX, curY))
                {
                    GridExploration.CommitNpcMovement(
                        runner,
                        $"actor:{liveActor.Id}",
                        startArea,
                        new WorldPoint(startArea.QualifiedId, curX, curY, 0.0),
                        new WorldPoint(startArea.QualifiedId, targetX, targetY, 0.0),
                        [(targetX, targetY)],
                        distance: 1.0,
                        continuous: false,
                        dice,
                        facts);
                    if (State.Ended || runner.IsAwaitingInput() || State.Area != startArea)
                    {
                        return false;
                    }

                    // Refresh live presence and occupancy in case a movement.committed listener dismissed or relocated actors (#12016).
                    IReadOnlyList<ActiveActor> refreshed = InArea(startArea);
                    liveByKey = IndexByTurnKey(refreshed);
                    occupied = BuildOccupancy(startArea, refreshed);
                }
            }
        }

        if (State.Ended || runner.IsAwaitingInput() || State.Area != startArea)
        {
            return false;
        }

        foreach ((ActiveActor nearby, Facing dir) in Adjacent())
        {
            if (nearby.OnContact && (nearby.Event is not null || (nearby.IsHostile && nearby.RoamingPartyId is not null)) && grid.CanCross(nearby.X, nearby.Y, Facings.Turn(dir, 2)))
            {
                EngageRoamingActor(nearby, dice, facts);
                runner.Puzzles.SyncWeightedTriggers(State.Area, dice, facts);
                return true;
            }
        }

        runner.Puzzles.SyncWeightedTriggers(State.Area, dice, facts);
        return false;
    }

    private (int X, int Y)? StepWandering(ActiveActor actor, AreaMap map, ResolvedTilemap? tilemap, AreaGrid grid, CellOccupancy occupied, DiceRoller dice)
    {
        if (actor.HasSchedule && Places.StationOf(State.Area, actor.Id) != (actor.HomeX, actor.HomeY))
        {
            if ((actor.X, actor.Y) != (actor.HomeX, actor.HomeY))
            {
                Places.ClearStation(State.Area, actor.Id);
                return StepToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied);
            }

            Places.SetStation(State.Area, actor.Id, actor.HomeX, actor.HomeY);
        }

        if (actor.Radius is int maxRadius && Distance(actor.X, actor.Y, actor.HomeX, actor.HomeY) > maxRadius)
        {
            return StepToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied);
        }

        // Roll 1..5: 5 stays put, 1..4 attempts N/E/S/W.
        int choice = (int)dice.Roll(1, 5);
        if (choice == 5)
        {
            return null;
        }

        Facing dir = (Facing)(choice - 1);
        if (map.EdgeOf(actor.X, actor.Y, dir) != Edge.Open)
        {
            return null;
        }

        (int nx, int ny) = map.StepFrom(actor.X, actor.Y, dir);
        if (!map.Contains(nx, ny) || occupied.IsBlocked(nx, ny))
        {
            return null;
        }

        if (actor.Radius is int radius && Distance(nx, ny, actor.HomeX, actor.HomeY) > radius)
        {
            return null;
        }

        // Never step onto doors, tile on_step triggers/exits, or authored cell events so wandering actors do not block exits or triggers.
        if (tilemap is not null && (tilemap.HasDoorTile(nx, ny) || HasTileStepTrigger(tilemap, nx, ny)))
        {
            return null;
        }

        if (runner.Grid.CellOf(State.Area, nx, ny) is (JsonElement cell, _) && cell.TryGetProperty("event", out _))
        {
            return null;
        }

        return (nx, ny);
    }

    private (int X, int Y)? StepPatrolling(ActiveActor actor, AreaGrid grid, CellOccupancy occupied)
    {
        IReadOnlyList<(int X, int Y)> waypoints = actor.Waypoints ?? [];
        if (waypoints.Count == 0)
        {
            return null;
        }

        int wpIndex = Places.WaypointOf(State.Area, actor.Id) % waypoints.Count;
        if ((actor.X, actor.Y) == waypoints[wpIndex])
        {
            wpIndex = (wpIndex + 1) % waypoints.Count;
            Places.SetWaypoint(State.Area, actor.Id, wpIndex);
        }

        (int X, int Y) goal = waypoints[wpIndex];
        (int X, int Y)? next = StepToward(grid, (actor.X, actor.Y), [goal], occupied);
        if (next == goal)
        {
            Places.SetWaypoint(State.Area, actor.Id, (wpIndex + 1) % waypoints.Count);
        }

        return next;
    }

    private (int X, int Y)? StepChasing(ActiveActor actor, AreaMap map, AreaGrid grid, CellOccupancy occupied)
    {
        if (CanContactParty(map, grid, actor.X, actor.Y))
        {
            return null;
        }

        bool inRange = actor.ChaseRange is null || Distance(actor.X, actor.Y, State.X, State.Y) <= actor.ChaseRange.Value;
        bool hasSight = !actor.ChaseSight
            || runner.World.InSight(GridWorld.Point(State.Area, actor.X, actor.Y), GridWorld.Point(State.Area, State.X, State.Y));
        if (inRange && hasSight)
        {
            List<(int X, int Y)> besideParty = [];
            foreach (Facing dir in Enum.GetValues<Facing>())
            {
                (int ax, int ay) = map.StepFrom(State.X, State.Y, dir);
                if (map.Contains(ax, ay) && !occupied.IsBlocked(ax, ay) && grid.CanCross(ax, ay, Facings.Turn(dir, 2)))
                {
                    besideParty.Add((ax, ay));
                }
            }

            return besideParty.Count > 0 ? StepToward(grid, (actor.X, actor.Y), besideParty, occupied) : null;
        }

        if (actor.HasSchedule && (actor.X, actor.Y) != (actor.HomeX, actor.HomeY))
        {
            return StepToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied);
        }

        return null;
    }

    private bool CanContactParty(AreaMap map, AreaGrid grid, int actorX, int actorY)
    {
        foreach (Facing dir in Enum.GetValues<Facing>())
        {
            (int nx, int ny) = map.StepFrom(actorX, actorY, dir);
            if (nx == State.X && ny == State.Y && grid.CanCross(actorX, actorY, dir))
            {
                return true;
            }
        }

        return false;
    }

    private static (int X, int Y)? StepToward(AreaGrid grid, (int X, int Y) from, IReadOnlyList<(int X, int Y)> goals, CellOccupancy occupied)
    {
        GridCell start = new(from.X, from.Y);
        HashSet<GridCell> blocked = occupied.BlockedCells(start);
        List<GridCell> goalCells = goals
            .Select(goal => new GridCell(goal.X, goal.Y))
            .Where(cell => !blocked.Contains(cell) && grid.Contains(cell))
            .ToList();
        if (goalCells.Count == 0)
        {
            return null;
        }

        GridCell? best = GridSearch.FirstStepToward(grid, start, goalCells, blocked);
        return best is GridCell step ? (step.X, step.Y) : null;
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

    /// <summary><c>talk [direction|name]</c>: runs the event of an actor beside or sharing the party's cell.</summary>
    internal bool HasTalkTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return true;
        }

        string trimmed = target.Trim();
        if (trimmed.StartsWith("to ", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[3..].TrimStart();
        }

        trimmed = AreaObjects.StripLeadingArticles(trimmed);
        if (Facings.TryParse(trimmed.ToLowerInvariant(), out _))
        {
            return true;
        }

        IReadOnlyList<(ActiveActor Actor, Facing Direction)> adjacent = Adjacent();
        List<(ActiveActor Actor, Facing Direction)> reachable = [.. adjacent];
        foreach (ActiveActor here in At(State.Area, State.X, State.Y))
        {
            reachable.Add((here, State.Facing));
        }

        if (AreaObjects.FindMatchingAdjacentActor(reachable, trimmed) is not null)
        {
            return true;
        }

        return InArea().Any(actor => AreaObjects.MatchesActorName(trimmed, actor.Id, actor.Name));
    }

    internal void Talk(string? target, DiceRoller dice, List<PlayFact> facts)
    {
        IReadOnlyList<(ActiveActor Actor, Facing Direction)> adjacent = Adjacent();
        List<(ActiveActor Actor, Facing Direction)> reachable = [.. adjacent];
        foreach (ActiveActor here in At(State.Area, State.X, State.Y))
        {
            reachable.Add((here, State.Facing));
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            if (reachable.Count == 0)
            {
                facts.Add(new RefusedFact("there is no one adjacent to talk to."));
                return;
            }

            if (reachable.Count == 1)
            {
                BeginTalk(reachable[0].Actor, reachable[0].Direction, dice, facts);
                return;
            }

            List<(ActiveActor Actor, Facing Direction)> facingActors = adjacent.Where(entry => entry.Direction == State.Facing).ToList();
            if (facingActors.Count > 0)
            {
                TalkAmong(facingActors, State.Facing, dice, facts);
                return;
            }

            string options = string.Join(", ", reachable.Select(entry =>
                entry.Actor.X == State.X && entry.Actor.Y == State.Y
                    ? $"{entry.Actor.Name} (here)"
                    : $"{entry.Actor.Name} ({Facings.Name(entry.Direction)})"));
            facts.Add(new RefusedFact($"several people are nearby: {options}. Use `talk <direction>` or `talk <name>`."));
            return;
        }

        string trimmed = target.Trim();
        if (trimmed.StartsWith("to ", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[3..].TrimStart();
        }

        trimmed = AreaObjects.StripLeadingArticles(trimmed);
        if (Facings.TryParse(trimmed.ToLowerInvariant(), out Facing requestedDir))
        {
            List<(ActiveActor Actor, Facing Direction)> inDirection = adjacent.Where(entry => entry.Direction == requestedDir).ToList();
            if (inDirection.Count == 0)
            {
                if (runner.AreaObjects.TryExecuteVerbNoun($"talk {trimmed}", dice, facts, reportNearMiss: false))
                {
                    return;
                }

                facts.Add(new RefusedFact($"there is no one {Facings.Name(requestedDir)} to talk to."));
                return;
            }

            TalkAmong(inDirection, requestedDir, dice, facts);
            return;
        }

        if (AreaObjects.FindMatchingAdjacentActor(reachable, trimmed) is (ActiveActor matchedActor, Facing matchedDir))
        {
            BeginTalk(matchedActor, matchedDir, dice, facts);
            return;
        }

        if (InArea().FirstOrDefault(actor => AreaObjects.MatchesActorName(trimmed, actor.Id, actor.Name)) is ActiveActor distant)
        {
            // A named actor within two cells can be hailed without chasing a
            // wandering step: the party turns toward them and starts the talk.
            int dx = Math.Abs(distant.X - State.X);
            int dy = Math.Abs(distant.Y - State.Y);
            if (Math.Max(dx, dy) <= 2)
            {
                BeginTalk(distant, AreaObjects.DirectionFromTo(State.X, State.Y, distant.X, distant.Y), dice, facts);
                return;
            }
            facts.Add(new RefusedFact($"{distant.Name} is too far away; move adjacent to talk."));
            return;
        }

        if (runner.AreaObjects.TryExecuteVerbNoun($"talk {trimmed}", dice, facts, reportNearMiss: true))
        {
            return;
        }

        facts.Add(new RefusedFact($"there is no one named '{trimmed}' nearby."));
    }

    /// <summary>Talks to the one of <paramref name="actors"/>, all <paramref name="direction"/> of the party, who has something to say.</summary>
    private void TalkAmong(List<(ActiveActor Actor, Facing Direction)> actors, Facing direction, DiceRoller dice, List<PlayFact> facts)
    {
        List<(ActiveActor Actor, Facing Direction)> talkable = actors.Where(entry => entry.Actor.Event is not null).ToList();
        if (talkable.Count > 1)
        {
            string options = string.Join(", ", talkable.Select(entry => $"{entry.Actor.Name} [{entry.Actor.Id}]"));
            facts.Add(new RefusedFact($"several people are {Facings.Name(direction)}: {options}. Use `talk <name>`."));
            return;
        }

        BeginTalk(talkable.Count == 1 ? talkable[0].Actor : actors[0].Actor, direction, dice, facts);
    }

    private void BeginTalk(ActiveActor actor, Facing direction, DiceRoller dice, List<PlayFact> facts)
    {
        State.Facing = direction;
        if (actor.Event is null && !(actor.IsHostile && actor.RoamingPartyId is not null))
        {
            facts.Add(new RefusedFact($"{actor.Name} has nothing to say."));
            return;
        }

        EngageRoamingActor(actor, dice, facts);
    }

    /// <summary>Passes <paramref name="count"/> grid turns in a turn-based area (<c>tick [n]</c>): each moves the area's actors as a party step does.</summary>
    internal void Tick(int count, DiceRoller dice, List<PlayFact> facts)
    {
        int steps = Math.Clamp(count, 1, 100);
        for (int i = 0; i < steps && !State.Ended && !runner.IsAwaitingInput(); i++)
        {
            Step(dice, facts);
        }
    }

    /// <summary>Runs a move_actor event: places its actor at its cell, or the party's.</summary>
    internal Definition? MoveByEvent(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        Definition targetArea = json.TryGetProperty("area", out _) ? runner.Rules.Reference(evt, "$.area") : State.Area;
        string actorId = json.GetProperty("actor").GetString()!;
        if (!CanAppearIn(runner.Rules, targetArea, actorId))
        {
            throw new RuleFailure(new ModuleDiagnostic("event.move-actor", $"Actor '{actorId}' is not declared in or scheduled to visit area '{targetArea.QualifiedId}'.", evt.Module, evt.File, "$.actor"));
        }

        int x;
        int y;
        if (json.TryGetProperty("at", out JsonElement atEl))
        {
            (x, y) = (atEl[0].GetInt32(), atEl[1].GetInt32());
        }
        else if (targetArea == State.Area)
        {
            (x, y) = (State.X, State.Y);
        }
        else
        {
            throw new RuleFailure(new ModuleDiagnostic(
                "event.move-actor",
                $"A move_actor event targeting another area ('{targetArea.QualifiedId}') must specify \"at\" coordinates when the party is in '{State.Area.QualifiedId}'.",
                evt.Module,
                evt.File,
                "$.at"));
        }

        AreaMap map = runner.Grid.Map(targetArea);
        if (!map.Contains(x, y))
        {
            throw new RuleFailure(new ModuleDiagnostic("event.move-actor", $"Destination [{x}, {y}] is outside area '{targetArea.QualifiedId}' ({map.Width}×{map.Height}).", evt.Module, evt.File, "$.at"));
        }

        // For cross-area visitors (scheduled into targetArea from another area), only apply the move
        // when the visitor is currently scheduled into targetArea so we never resurrect an absent/sleeping actor.
        ActiveActor? present = InArea(targetArea).FirstOrDefault(a => string.Equals(a.Id, actorId, StringComparison.Ordinal));
        if (Declares(targetArea, actorId) || present is not null)
        {
            (int startX, int startY) = present is not null
                ? (present.X, present.Y)
                : Places.PositionOf(targetArea, actorId, (x, y));
            Places.SetPosition(targetArea, actorId, x, y);
            // Emit movement.committed only when a live present actor was displaced; absent/hidden parking updates stay silent (#12016).
            if (present is not null && (x, y) != (startX, startY))
            {
                double distance = Math.Abs(x - startX) + Math.Abs(y - startY);
                GridExploration.CommitNpcMovement(
                    runner,
                    $"actor:{actorId}",
                    targetArea,
                    new WorldPoint(targetArea.QualifiedId, startX, startY, 0.0),
                    new WorldPoint(targetArea.QualifiedId, x, y, 0.0),
                    [(x, y)],
                    distance,
                    continuous: false,
                    dice,
                    facts);
            }
        }

        return runner.Chain.Next(evt, "$.next");
    }

    /// <summary>Returns the actor's current behavior state in <paramref name="area"/> (or empty string if not found).</summary>
    public string BehaviorStateOf(Definition area, string actorId)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return "";
        }

        ActiveActor? active = InArea(area).FirstOrDefault(a => string.Equals(a.Id, actorId, StringComparison.Ordinal));
        return active?.BehaviorState ?? Places.BehaviorStateOf(area, actorId) ?? "";
    }

    /// <summary>
    /// Moves a present area actor to explicit coordinates or by direction and steps, enforcing walls,
    /// tilemap passability, party cell, actor occupancy, and blocking board objects when <paramref name="checkCollision"/> is true.
    /// </summary>
    internal string? MoveActor(
        Definition area,
        string actorId,
        (int X, int Y)? explicitAt,
        string? direction,
        int steps,
        bool checkCollision,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        IReadOnlyList<ActiveActor> activeActors = InArea(area);
        ActiveActor? actor = activeActors.FirstOrDefault(a => string.Equals(a.Id, actorId, StringComparison.Ordinal));
        if (actor is null)
        {
            return $"actor '{actorId}' is not present in area '{area.QualifiedId}'.";
        }

        if (actor.RoamingPartyId is not null)
        {
            return $"actor '{actorId}' is a roaming party; use move_roaming_party instead of move_actor.";
        }

        int startX = actor.X;
        int startY = actor.Y;
        AreaMap map = runner.Grid.Map(area);
        AreaGrid grid = new(runner, area);
        runner.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        CellOccupancy occupied = BuildOccupancy(area, activeActors);

        bool CellPassable(int x, int y)
        {
            if (!map.Contains(x, y))
            {
                return false;
            }

            if (!checkCollision)
            {
                return true;
            }

            if (occupied.IsBlocked(x, y))
            {
                return false;
            }

            if (tilemap is not null && !runner.Grid.IsTilemapCellPassable(area, tilemap, x, y, out _))
            {
                return false;
            }

            return true;
        }

        if (explicitAt is (int tx, int ty))
        {
            if (!map.Contains(tx, ty))
            {
                return $"destination [{tx}, {ty}] is outside area '{area.QualifiedId}'.";
            }

            if ((tx, ty) != (startX, startY) && !CellPassable(tx, ty))
            {
                return $"cell [{tx}, {ty}] is blocked for actor '{actorId}'.";
            }

            Places.SetPosition(area, actorId, tx, ty);
            if ((tx, ty) != (startX, startY))
            {
                double distance = Math.Abs(tx - startX) + Math.Abs(ty - startY);
                GridExploration.CommitNpcMovement(
                    runner,
                    $"actor:{actorId}",
                    area,
                    new WorldPoint(area.QualifiedId, startX, startY, 0.0),
                    new WorldPoint(area.QualifiedId, tx, ty, 0.0),
                    [(tx, ty)],
                    distance,
                    continuous: false,
                    dice,
                    facts);
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(direction))
        {
            return "move_actor needs either 'at' or 'direction'.";
        }

        string dirKey = direction.Trim().ToLowerInvariant();
        int totalSteps = Math.Max(1, steps);
        (int cx, int cy) = (startX, startY);
        List<(int X, int Y)> crossedCells = [];

        for (int stepIndex = 0; stepIndex < totalSteps; stepIndex++)
        {
            (int nx, int ny)? next = null;
            if (dirKey == "toward_party")
            {
                if (area != State.Area)
                {
                    return "cannot move toward_party when targeting a different area.";
                }

                if (CanContactParty(map, grid, cx, cy))
                {
                    break;
                }

                if (checkCollision)
                {
                    List<(int X, int Y)> besideParty = [];
                    foreach (Facing f in Enum.GetValues<Facing>())
                    {
                        (int ax, int ay) = map.StepFrom(State.X, State.Y, f);
                        if (CellPassable(ax, ay) && grid.CanCross(ax, ay, Facings.Turn(f, 2)))
                        {
                            besideParty.Add((ax, ay));
                        }
                    }

                    if (besideParty.Count > 0)
                    {
                        next = StepToward(grid, (cx, cy), besideParty, occupied);
                    }
                }

                if (next is null)
                {
                    int curDist = Distance(cx, cy, State.X, State.Y);
                    foreach (Facing f in Enum.GetValues<Facing>())
                    {
                        if (checkCollision && !grid.CanCross(cx, cy, f))
                        {
                            continue;
                        }

                        (int ax, int ay) = map.StepFrom(cx, cy, f);
                        if (CellPassable(ax, ay) && Distance(ax, ay, State.X, State.Y) < curDist)
                        {
                            next = (ax, ay);
                            break;
                        }
                    }
                }
            }
            else if (dirKey == "away_from_party")
            {
                if (area != State.Area)
                {
                    return "cannot move away_from_party when targeting a different area.";
                }

                int bestDist = Distance(cx, cy, State.X, State.Y);
                foreach (Facing f in Enum.GetValues<Facing>())
                {
                    if (checkCollision && !grid.CanCross(cx, cy, f))
                    {
                        continue;
                    }

                    (int ax, int ay) = map.StepFrom(cx, cy, f);
                    int d = Distance(ax, ay, State.X, State.Y);
                    if (CellPassable(ax, ay) && d > bestDist)
                    {
                        bestDist = d;
                        next = (ax, ay);
                    }
                }
            }
            else if (Facings.TryParse(dirKey, out Facing cardinal))
            {
                if (!checkCollision || grid.CanCross(cx, cy, cardinal))
                {
                    (int ax, int ay) = map.StepFrom(cx, cy, cardinal);
                    if (CellPassable(ax, ay))
                    {
                        next = (ax, ay);
                    }
                }
            }
            else
            {
                return $"unknown move_actor direction '{direction}'.";
            }

            if (next is not (int stepX, int stepY))
            {
                break;
            }

            occupied.Move((cx, cy), (stepX, stepY));
            (cx, cy) = (stepX, stepY);
            crossedCells.Add((stepX, stepY));
        }

        if (crossedCells.Count == 0)
        {
            return $"actor '{actorId}' could not move {direction}.";
        }

        Places.SetPosition(area, actorId, cx, cy);
        GridExploration.CommitNpcMovement(
            runner,
            $"actor:{actorId}",
            area,
            new WorldPoint(area.QualifiedId, startX, startY, 0.0),
            new WorldPoint(area.QualifiedId, cx, cy, 0.0),
            crossedCells,
            distance: crossedCells.Count,
            continuous: false,
            dice,
            facts);
        return null;
    }

    /// <summary>
    /// Pushes the party up to <paramref name="distance"/> cells along <paramref name="direction"/>,
    /// respecting walls, closed doors, map bounds, blocking actors, blocking board objects, and carried attachments.
    /// </summary>
    internal string? PushParty(Facing direction, int distance, string? failedText, DiceRoller dice, List<PlayFact> facts)
    {
        Definition area = State.Area;
        AreaMap map = runner.Grid.Map(area);
        runner.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        int maxSteps = Math.Max(1, distance);
        int startX = State.X;
        int startY = State.Y;
        int moved = 0;
        List<(int X, int Y)> pushedCells = [];

        for (int i = 0; i < maxSteps; i++)
        {
            Edge edge = AreaMap.EffectiveEdge(runner.Grid.EdgeFor(map, State.X, State.Y, direction), direction);
            if (edge is not (Edge.Open or Edge.Illusory))
            {
                break;
            }

            (int nx, int ny) = map.StepFrom(State.X, State.Y, direction);
            if (!map.Wrap && !map.Contains(nx, ny))
            {
                break;
            }

            if (tilemap is not null && !runner.Grid.IsTilemapCellPassable(area, tilemap, nx, ny, out _))
            {
                break;
            }

            if (At(area, nx, ny).Any(a => !a.Passable))
            {
                break;
            }

            HashSet<string> attachedIds = runner.Board.AttachedIdsIn(area);
            if (runner.Board.BlockingAt(area, nx, ny, attachedIds) is not null)
            {
                break;
            }

            if (attachedIds.Count > 0 && !runner.Board.CanMovePartyWithAttachments(area, State.X, State.Y, nx, ny, direction, out _))
            {
                break;
            }

            (State.X, State.Y) = (nx, ny);
            if (attachedIds.Count > 0)
            {
                runner.Board.MoveAttachmentsWithParty(area, nx, ny);
            }

            pushedCells.Add((nx, ny));
            moved++;
        }

        if (moved == 0)
        {
            if (!string.IsNullOrWhiteSpace(failedText))
            {
                facts.Add(new TextFact(failedText));
            }

            return $"party could not be pushed {Facings.Name(direction)}.";
        }

        facts.Add(new MovedFact(State.X, State.Y, State.Facing));
        facts.Add(new PartyPushedFact(Facings.Name(direction), startX, startY, State.X, State.Y, moved));
        runner.Lighting.RecordExploredCells();
        runner.Puzzles.SyncWeightedTriggers(area, dice, facts);
        GridExploration.RaiseMovementCommitted(
            runner,
            new CommittedMovement
            {
                Mover = "party",
                Cause = "forced",
                AreaId = area.QualifiedId,
                Start = new WorldPoint(area.QualifiedId, startX, startY, 0.0),
                End = new WorldPoint(area.QualifiedId, State.X, State.Y, 0.0),
                CrossedCells = pushedCells,
                Distance = moved,
                Continuous = false,
                HasTravelStep = false,
                EnteredNewCell = pushedCells.Count > 0,
                StepMs = 0,
            },
            completedSteps: 0,
            dice,
            facts);
        return null;
    }

    /// <summary>Updates an area actor's persisted behavior state, optional live sprite override, turn cadence, and/or tags.</summary>
    internal string? SetActorBehaviorState(
        Definition area,
        string actorId,
        string? behaviorState,
        string? spriteId,
        int? actsEveryTurns,
        List<PlayFact> facts,
        string? addTag = null,
        string? removeTag = null)
    {
        if (!CanAppearIn(runner.Rules, area, actorId))
        {
            return $"actor '{actorId}' is not declared in area '{area.QualifiedId}'.";
        }

        if (!string.IsNullOrWhiteSpace(addTag) || !string.IsNullOrWhiteSpace(removeTag))
        {
            Definition tagArea = CanonicalTagArea(area, actorId) ?? area;
            HashSet<string> nextTags = new(TagsOf(tagArea, actorId), StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(addTag))
            {
                nextTags.Add(addTag.Trim());
            }

            if (!string.IsNullOrWhiteSpace(removeTag))
            {
                nextTags.Remove(removeTag.Trim());
            }

            Places.SetTags(tagArea, actorId, nextTags);
        }

        if (behaviorState is not null)
        {
            if (string.IsNullOrWhiteSpace(behaviorState))
            {
                return "actor behavior state must be non-empty.";
            }

            Places.SetBehaviorState(area, actorId, behaviorState);
        }

        if (spriteId is not null)
        {
            if (string.IsNullOrWhiteSpace(spriteId))
            {
                Places.SetSpriteOverride(area, actorId, null);
            }
            else
            {
                Definition? asset = runner.Rules.Find(DefinitionTypes.Asset, spriteId, out _)
                    ?? runner.Rules.OfType(DefinitionTypes.Asset).FirstOrDefault(a => string.Equals(a.Id, spriteId, StringComparison.OrdinalIgnoreCase));
                if (asset is null)
                {
                    return $"unknown sprite asset '{spriteId}'.";
                }

                Places.SetSpriteOverride(area, actorId, asset.QualifiedId);
            }
        }

        if (actsEveryTurns is int cadence)
        {
            if (cadence < 1)
            {
                return "acts_every_turns must be at least 1.";
            }

            Places.SetActsEvery(area, actorId, cadence);
            Places.SetTurnCountdown(area, actorId, cadence);
        }

        ActiveActor? updated = InArea(area).FirstOrDefault(a => string.Equals(a.Id, actorId, StringComparison.Ordinal));
        facts.Add(new ActorStateChangedFact(
            actorId,
            updated?.Name ?? actorId,
            area.QualifiedId,
            updated?.BehaviorState ?? behaviorState ?? "default",
            updated?.Sprite.QualifiedId ?? spriteId,
            updated?.ActsEveryTurns ?? actsEveryTurns));
        return null;
    }
}
