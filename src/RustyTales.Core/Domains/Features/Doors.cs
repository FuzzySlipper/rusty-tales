using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>An area's doors: opening by key, check or event, and the doors events open and close.</summary>
public sealed class Doors(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    private sealed record DoorInfo(Facing Direction, int Index, AreaEdge Edge, JsonElement Descriptor)
    {
        public bool HasDescriptor => Descriptor.ValueKind != JsonValueKind.Undefined;
    }

    internal void Open(string method, string? direction, DiceRoller dice, List<PlayFact> facts)
    {
        Facing facing;
        if (direction is null)
        {
            facing = State.Facing;
        }
        else if (!Facings.TryParse(direction, out facing))
        {
            facts.Add(new RefusedFact($"'{direction}' is not a direction: {string.Join(", ", Facings.Names)}."));
            return;
        }

        Open(facing, method, dice, facts);
    }

    internal bool Open(Facing direction, string method, DiceRoller dice, List<PlayFact> facts)
    {
        AreaMap map = runner.Grid.Map(State.Area);
        Edge raw = runner.Grid.BaseEdgeFor(State.Area, map, State.X, State.Y, direction);
        if (raw != Edge.Door)
        {
            if (raw == Edge.Secret && State.FoundSecrets.Contains(State.EdgeKey(State.Area, new AreaEdge(State.X, State.Y, direction))))
            {
                return true;
            }

            facts.Add(new RefusedFact(raw == Edge.Secret
                ? $"a secret door is hidden {Facings.Name(direction)}; search there first."
                : $"there is no door {Facings.Name(direction)}."));
            return false;
        }

        DoorInfo door = DoorAt(direction)!;
        return OpenDoorInfo(door, method, dice, facts);
    }

    /// <summary>Opens a specific canonical <c>area.map</c> door edge (used by 3D continuous reticle targeting).</summary>
    internal bool OpenEdge(AreaEdge rawEdge, string method, DiceRoller dice, List<PlayFact> facts)
    {
        AreaMap map = runner.Grid.Map(State.Area);
        AreaEdge canonical = rawEdge.Canonical;
        Facing partySideFacing = ResolvePartySideFacing(canonical);
        if (!map.ContainsEdge(canonical.X, canonical.Y, canonical.Facing))
        {
            facts.Add(new RefusedFact("there is no door there."));
            return false;
        }

        Edge raw = runner.Grid.BaseEdgeFor(State.Area, map, canonical.X, canonical.Y, canonical.Facing);
        if (raw != Edge.Door)
        {
            if (raw == Edge.Secret && State.FoundSecrets.Contains(State.EdgeKey(State.Area, canonical)))
            {
                if (ContinuousWorldDomain.IsActive(State) && State.OpenedDoors.Add(State.EdgeKey(State.Area, canonical)))
                {
                    facts.Add(new DoorFact(partySideFacing, method, true));
                }

                return true;
            }

            facts.Add(new RefusedFact("there is no door there."));
            return false;
        }

        DoorInfo door = DoorForEdge(canonical, partySideFacing);
        return OpenDoorInfo(door, method, dice, facts);
    }

    private Facing ResolvePartySideFacing(AreaEdge canonical)
    {
        if (ContinuousWorldDomain.IsActive(State) && ContinuousWorldDomain.Find(State.Domains) is ContinuousPoseState pose)
        {
            return canonical.Facing switch
            {
                Facing.North => pose.Y >= canonical.Y ? Facing.North : Facing.South,
                Facing.South => pose.Y <= canonical.Y + 1.0 ? Facing.South : Facing.North,
                Facing.West => pose.X >= canonical.X ? Facing.West : Facing.East,
                _ => pose.X <= canonical.X + 1.0 ? Facing.East : Facing.West,
            };
        }

        return State.X == canonical.X && State.Y == canonical.Y
            ? canonical.Facing
            : Facings.Opposite(canonical.Facing);
    }

    /// <summary>
    /// Counts a shut door as shot or blown to pieces, and so as opened. False for one that is open or broken already, and for
    /// a locked one, which only a blast opens and only when its <c>doors</c> entry lets one.
    /// </summary>
    public bool Break(Definition area, AreaEdge edge, bool byBlast = false)
    {
        string key = State.EdgeKey(area, edge.Canonical);
        return !State.OpenedDoors.Contains(key) && Breaks(area, edge, byBlast) && State.Features.BrokenDoors.Add(key) && State.OpenedDoors.Add(key);
    }

    /// <summary>Whether a shut door can be broken at all.</summary>
    public bool Breaks(Definition area, AreaEdge edge, bool byBlast) =>
        !State.Features.BrokenDoors.Contains(State.EdgeKey(area, edge.Canonical))
        && (!DescribeEdge(area, edge).Locked || (byBlast && EntryOf(area, edge) is { Index: >= 0, Entry: JsonElement entry } && entry.OptionalBoolean("blasts") == true));

    /// <summary>The entry of <c>area.doors</c> for a door edge and its place in the list; undefined and -1 for a door without one.</summary>
    private static (JsonElement Entry, int Index) EntryOf(Definition area, AreaEdge edge)
    {
        if (area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            for (int i = 0; i < doors.GetArrayLength(); i++)
            {
                JsonElement at = doors[i].GetProperty("at");
                Facings.TryParse(doors[i].GetProperty("facing").GetString()!, out Facing facing);
                if (new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), facing).Canonical == edge.Canonical)
                {
                    return (doors[i], i);
                }
            }
        }

        return (default, -1);
    }

    /// <summary>Returns optional descriptor metadata (id, locked, trapped, keyName) for a canonical map door edge.</summary>
    internal (string? Id, bool Locked, bool Trapped, string? KeyName) DescribeEdge(Definition area, AreaEdge rawEdge)
    {
        AreaEdge canonical = rawEdge.Canonical;
        (JsonElement descriptor, int descriptorIndex) = EntryOf(area, canonical);
        string edgeKey = State.EdgeKey(area, canonical);
        string? id = descriptor.ValueKind == JsonValueKind.Object && descriptor.TryGetProperty("id", out JsonElement idEl)
            ? idEl.GetString()
            : null;
        bool locked = IsDoorLocked(edgeKey, descriptor);
        bool trapped = EffectiveDoorTrap(edgeKey, descriptor) is { Armed: true };
        string? keyName = null;
        if (descriptorIndex >= 0
            && descriptor.ValueKind == JsonValueKind.Object
            && descriptor.TryGetProperty("key", out _)
            && Rules.TryReference(area, $"$.doors[{descriptorIndex}].key") is Definition keyDef)
        {
            keyName = keyDef.Name;
        }

        return (id, locked, trapped, keyName);
    }

    private bool OpenDoorInfo(DoorInfo door, string method, DiceRoller dice, List<PlayFact> facts)
    {
        Facing direction = door.Direction;
        string key = State.EdgeKey(State.Area, door.Edge);
        if (State.OpenedDoors.Contains(key))
        {
            facts.Add(new TextFact($"The door {Facings.Name(direction)} is already open."));
            return true;
        }

        if (!door.HasDescriptor)
        {
            if (State.Features.LockedDoors.Contains(key))
            {
                facts.Add(new DoorFact(direction, method, false));
                return false;
            }

            if (ContinuousWorldDomain.IsActive(State))
            {
                State.OpenedDoors.Add(key);
                facts.Add(new DoorFact(direction, method, true));
            }

            SpringDoorTrapIfArmed(key, default, dice, facts);
            return true;
        }

        if (OpeningHoursSchedule.TryRead(door.Descriptor, $"$.doors[{door.Index}]") is OpeningHoursSchedule schedule)
        {
            (bool isOpen, string? closedMessage) = schedule.Check(runner.CurrentDate);
            if (!isOpen)
            {
                if (schedule.ClosedEventPath is string closedEventPath)
                {
                    runner.Chain.Run(Rules.Reference(State.Area, closedEventPath), dice, facts);
                    return false;
                }

                facts.Add(new RefusedFact(closedMessage!));
                return false;
            }
        }

        if (!Locked(door))
        {
            SpringDoorTrapIfArmed(key, door.Descriptor, dice, facts);
            MarkOpen(door, "unlocked", facts);
            return true;
        }

        if (method is "pick" or "force")
        {
            return CheckDoor(door, method, dice, facts);
        }

        if (HasKey(door))
        {
            MarkOpen(door, "key", facts);
            return true;
        }

        if (door.Descriptor.TryGetProperty("event", out _))
        {
            runner.Chain.Run(Rules.Reference(State.Area, $"$.doors[{door.Index}].event"), dice, facts);
            if (State.OpenedDoors.Contains(key))
            {
                return true;
            }

            facts.Add(new RefusedFact($"the door {Facings.Name(direction)} is still locked after its event."));
            return false;
        }

        string ways = FormatLockWays(door, direction);
        facts.Add(new RefusedFact($"the door {Facings.Name(direction)} is locked; {ways}."));
        return false;
    }

    /// <summary>
    /// Preview whether a party step from (<paramref name="x"/>, <paramref name="y"/>) toward
    /// <paramref name="direction"/> in <paramref name="area"/> will be refused by a locked or
    /// schedule-closed door before starting a timed tactical motion (avoiding a misleading
    /// "steps from X to Y" message when the door cannot open).
    /// </summary>
    internal string? BlockedStepReason(Definition area, int x, int y, Facing direction)
    {
        if (area != State.Area)
        {
            return null;
        }

        AreaMap map = runner.Grid.Map(area);
        if (!map.ContainsEdge(x, y, direction))
        {
            return null;
        }

        Edge raw = runner.Grid.BaseEdgeFor(area, map, x, y, direction);
        if (raw != Edge.Door)
        {
            return null;
        }

        AreaEdge canonical = new AreaEdge(x, y, direction).Canonical;
        string edgeKey = State.EdgeKey(area, canonical);
        if (State.OpenedDoors.Contains(edgeKey))
        {
            return null;
        }

        DoorInfo door = DoorForEdge(canonical, direction);
        if (!door.HasDescriptor)
        {
            return State.Features.LockedDoors.Contains(edgeKey)
                ? $"the door {Facings.Name(direction)} is locked."
                : null;
        }

        if (OpeningHoursSchedule.TryRead(door.Descriptor, $"$.doors[{door.Index}]") is OpeningHoursSchedule schedule)
        {
            (bool isOpen, string? closedMessage) = schedule.Check(runner.CurrentDate);
            if (!isOpen && schedule.ClosedEventPath is null)
            {
                return closedMessage;
            }
        }

        if (!Locked(door) || HasKey(door) || door.Descriptor.TryGetProperty("event", out _))
        {
            return null;
        }

        return $"the door {Facings.Name(direction)} is locked; {FormatLockWays(door, direction)}.";
    }

    private string FormatLockWays(DoorInfo door, Facing direction)
    {
        string? requiredKeyName = door.Descriptor.TryGetProperty("key", out _)
            && Rules.TryReference(State.Area, $"$.doors[{door.Index}].key") is Definition keyDef
            ? keyDef.Name
            : null;

        List<string> alternatives = [];
        if (door.Descriptor.TryGetProperty("pick", out _))
        {
            alternatives.Add($"pick {Facings.Name(direction)}");
        }

        if (door.Descriptor.TryGetProperty("force", out _))
        {
            alternatives.Add($"force {Facings.Name(direction)}");
        }

        if (requiredKeyName is not null)
        {
            return alternatives.Count == 0
                ? $"requires {requiredKeyName}"
                : $"requires {requiredKeyName}, or try {string.Join(" or ", alternatives)}";
        }

        return alternatives.Count > 0
            ? $"try {string.Join(" or ", alternatives)}"
            : "no key, check or event opens it";
    }

    private bool CheckDoor(DoorInfo door, string method, DiceRoller dice, List<PlayFact> facts)
    {
        if (!door.Descriptor.TryGetProperty(method, out _))
        {
            facts.Add(new RefusedFact($"the door has no {method} check."));
            return false;
        }

        Definition check = Rules.Reference(State.Area, $"$.doors[{door.Index}].{method}");
        Evaluator evaluator = new(Rules, dice);
        int before = dice.Rolls.Count;
        bool succeeded = false;
        foreach (Character character in State.Party)
        {
            if (runner.PartyStatus.CharacterCheck(check, character, evaluator, dice, facts))
            {
                succeeded = true;
                break;
            }
        }

        DoorFact fact = new(door.Direction, method, succeeded) { Rolls = dice.Rolls.Skip(before).ToList() };
        if (succeeded)
        {
            State.OpenedDoors.Add(State.EdgeKey(State.Area, door.Edge));
        }

        facts.Add(fact);
        return succeeded;
    }

    private bool HasKey(DoorInfo door)
    {
        if (!door.Descriptor.TryGetProperty("key", out _))
        {
            return false;
        }

        Definition key = Rules.Reference(State.Area, $"$.doors[{door.Index}].key");
        return State.CarriedItems.Contains(key);
    }

    private bool Locked(DoorInfo door) => IsDoorLocked(State.EdgeKey(State.Area, door.Edge), door.HasDescriptor ? door.Descriptor : default);

    internal bool IsDoorLocked(string edgeKey, JsonElement descriptor)
    {
        if (State.Features.LockedDoors.Contains(edgeKey))
        {
            return true;
        }

        if (State.Features.UnlockedDoors.Contains(edgeKey))
        {
            return false;
        }

        if (descriptor.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return !descriptor.TryGetProperty("locked", out JsonElement locked) || locked.GetBoolean();
    }

    internal WorldTrapState? EffectiveDoorTrap(string edgeKey, JsonElement descriptor)
    {
        if (State.Features.DoorTraps.TryGetValue(edgeKey, out WorldTrapState? runtime))
        {
            return runtime.Armed ? runtime : null;
        }

        if (descriptor.ValueKind == JsonValueKind.Object
            && descriptor.TryGetProperty("trap", out JsonElement trapEl)
            && trapEl.ValueKind == JsonValueKind.Object)
        {
            string? damage = trapEl.TryGetProperty("damage", out JsonElement dmg) && dmg.ValueKind == JsonValueKind.String ? dmg.GetString() : "1d6";
            string? track = trapEl.TryGetProperty("track", out JsonElement tr) && tr.ValueKind == JsonValueKind.String ? tr.GetString() : null;
            string? text = trapEl.TryGetProperty("text", out JsonElement tx) && tx.ValueKind == JsonValueKind.String ? tx.GetString() : null;
            int? dc = trapEl.TryGetProperty("disarm_dc", out JsonElement dcEl) && dcEl.ValueKind == JsonValueKind.Number ? dcEl.GetInt32() : null;
            return new WorldTrapState(Armed: true, Detected: false, damage, track, text, dc);
        }

        return null;
    }

    internal void SpringDoorTrapIfArmed(string edgeKey, JsonElement descriptor, DiceRoller dice, List<PlayFact> facts)
    {
        if (EffectiveDoorTrap(edgeKey, descriptor) is not WorldTrapState trap || !trap.Armed)
        {
            return;
        }

        State.Features.DoorTraps[edgeKey] = trap with { Armed = false, Detected = true };
        WorldSpellOperations.SpringTrapOnParty(runner, trap, "the door", dice, facts);
    }

    private void MarkOpen(DoorInfo door, string method, List<PlayFact> facts)
    {
        State.OpenedDoors.Add(State.EdgeKey(State.Area, door.Edge));
        facts.Add(new DoorFact(door.Direction, method, true));
    }

    private DoorInfo? DoorAt(Facing direction)
    {
        AreaMap map = runner.Grid.Map(State.Area);
        if (runner.Grid.BaseEdgeFor(State.Area, map, State.X, State.Y, direction) != Edge.Door)
        {
            return null;
        }

        AreaEdge edge = new AreaEdge(State.X, State.Y, direction).Canonical;
        return DoorForEdge(edge, direction);
    }

    private DoorInfo DoorForEdge(AreaEdge edge, Facing? directionOverride = null)
    {
        Facing dir = directionOverride ?? edge.Facing;
        if (State.Area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            int index = 0;
            foreach (JsonElement descriptor in doors.EnumerateArray())
            {
                JsonElement at = descriptor.GetProperty("at");
                Facings.TryParse(descriptor.GetProperty("facing").GetString()!, out Facing facing);
                if (new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), facing).Canonical == edge)
                {
                    return new DoorInfo(dir, index, edge, descriptor);
                }

                index++;
            }
        }

        return new DoorInfo(dir, -1, edge, default);
    }

    private DoorInfo? DoorById(string id) => DoorById(State.Area, id);

    private static DoorInfo? DoorById(Definition area, string id)
    {
        if (!area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            return null;
        }

        int index = 0;
        foreach (JsonElement descriptor in doors.EnumerateArray())
        {
            if (descriptor.GetProperty("id").GetString() == id)
            {
                JsonElement at = descriptor.GetProperty("at");
                Facings.TryParse(descriptor.GetProperty("facing").GetString()!, out Facing facing);
                AreaEdge edge = new AreaEdge(at[0].GetInt32(), at[1].GetInt32(), facing).Canonical;
                return new DoorInfo(facing, index, edge, descriptor);
            }

            index++;
        }

        return null;
    }

    internal void OpenByEvent(Definition owner, string id, List<PlayFact> facts)
    {
        Definition area = owner.Type == DefinitionTypes.Area ? owner : State.Area;
        DoorInfo? door = DoorById(area, id);
        if (door is null)
        {
            throw new RuleFailure(new ModuleDiagnostic("event.open", $"Area {area.QualifiedId} has no door '{id}'.", owner.Module, owner.File, "$.door"));
        }

        AreaMap map = runner.Grid.Map(area);
        if (!map.ContainsEdge(door.Edge.X, door.Edge.Y, door.Edge.Facing)
            || runner.Grid.BaseEdgeFor(area, map, door.Edge.X, door.Edge.Y, door.Edge.Facing) != Edge.Door)
        {
            throw new RuleFailure(new ModuleDiagnostic("event.open", $"Door '{id}' in {area.QualifiedId} is not a DD map edge.", owner.Module, owner.File, "$.door"));
        }

        string key = State.EdgeKey(area, door.Edge);
        if (State.OpenedDoors.Add(key))
        {
            facts.Add(new DoorFact(door.Direction, "event", true));
        }
    }

    internal void CloseDoorById(Definition area, string id)
    {
        if (DoorById(area, id) is DoorInfo door)
        {
            string key = State.EdgeKey(area, door.Edge);
            if (!State.Features.BrokenDoors.Contains(key))
            {
                State.OpenedDoors.Remove(key);
            }
        }
    }

    /// <summary>Searches the walls around the party, or one side, for an undiscovered secret door, with the area's search check.</summary>
    internal void Search(string? direction, DiceRoller dice, List<PlayFact> facts)
    {
        AreaMap map = runner.Grid.Map(State.Area);
        List<Facing> sides;
        if (direction is null)
        {
            sides = [ State.Facing, Facings.Turn(State.Facing, 1), Facings.Turn(State.Facing, 2), Facings.Turn(State.Facing, 3) ];
        }
        else if (Facings.TryParse(direction, out Facing parsed))
        {
            sides = [parsed];
        }
        else
        {
            facts.Add(new RefusedFact($"'{direction}' is not a direction: {string.Join(", ", Facings.Names)}."));
            return;
        }

        Facing? target = sides.Where(side => runner.Grid.BaseEdgeFor(State.Area, map, State.X, State.Y, side) == Edge.Secret
            && !State.FoundSecrets.Contains(State.EdgeKey(State.Area, new AreaEdge(State.X, State.Y, side)))).Cast<Facing?>().FirstOrDefault();
        if (target is null)
        {
            // Searching a cell can surface a hidden cache or fixture, but it
            // must not reopen a conversation: dialogue scenes are entered
            // with interact/talk, not as a side effect of search.
            bool dialogueCell = false;
            if (runner.Grid.CellOf(State.Area, State.X, State.Y) is (JsonElement cell, int cellIndex)
                && cell.TryGetProperty("event", out _))
            {
                Definition? cellEvent = Rules.Reference(State.Area, $"$.cells[{cellIndex}].event");
                dialogueCell = cellEvent is not null
                    && cellEvent.Json.TryGetProperty("kind", out JsonElement kind)
                    && kind.GetString() is "scene" or "menu";
            }

            if (!dialogueCell && runner.Interactions.TryInteract(direction, dice, facts, quietRefusal: true))
            {
                return;
            }

            facts.Add(new TextFact("The party finds no undiscovered secret door here."));
            return;
        }

        Definition? check = State.Area.Json.TryGetProperty("search", out _)
            ? Rules.Reference(State.Area, "$.search")
            : Rules.Find(DefinitionTypes.Check, "search", out _);
        if (check is null)
        {
            facts.Add(new RefusedFact($"the area has a secret door but no search check; give the area a \"search\" check reference or define a check named search in its ruleset."));
            return;
        }

        Evaluator evaluator = new(Rules, dice);
        int before = dice.Rolls.Count;
        bool found = false;
        foreach (Character character in State.Party)
        {
            if (runner.PartyStatus.CharacterCheck(check, character, evaluator, dice, facts))
            {
                found = true;
                break;
            }
        }

        SearchFact result = new(target.Value, found) { Rolls = dice.Rolls.Skip(before).ToList() };
        if (found)
        {
            State.FoundSecrets.Add(State.EdgeKey(State.Area, new AreaEdge(State.X, State.Y, target.Value)));
        }

        facts.Add(result);
    }
}
