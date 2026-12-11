using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>A module-authored presentation alternative for a current text event.</summary>
public sealed record ViewPresentation(string Mode, string Text, Definition? Picture);

/// <summary>A character left stranded or fallen at a dungeon cell after a non-fatal party wipe, awaiting recovery by a rescue party.</summary>
public sealed record StrandedCharacter(Character Character, Definition Area, int X, int Y);

/// <summary>One monster member inside an on-map hostile actor's pack.</summary>
public sealed class ActorCombatantMember
{
    public required string Name { get; init; }

    public Dictionary<string, TrackValue> Tracks { get; } = new(StringComparer.Ordinal);

    public List<Definition> Conditions { get; } = [];

    /// <summary>Remaining rounds for timed conditions on this hostile combatant.</summary>
    public Dictionary<Definition, decimal> ConditionRounds { get; } = [];

    /// <summary>Explicit numeric values bound when a condition was applied to this hostile combatant.</summary>
    public Dictionary<Definition, Dictionary<string, decimal>> ConditionValues { get; } = [];

    public Dictionary<Definition, int> CastsLeft { get; } = [];

    /// <summary>Integer action cooldown, in grid beats, persisted for real-time areas (#11430).</summary>
    public int Cooldown { get; set; }

    public bool Defeated { get; set; }
}

/// <summary>Live persisted state of one hostile on-map combatant actor (pack members and defeat status).</summary>
public sealed class ActorCombatantState
{
    public List<ActorCombatantMember> Members { get; } = [];

    public bool Defeated { get; set; }
}

/// <summary>An item stack resting on a dungeon floor cell (persisted across saves).</summary>
public sealed class FloorItem
{
    public required Definition Area { get; init; }

    public int X { get; set; }

    public int Y { get; set; }

    public required ItemCopy Copy { get; init; }

    public int Count { get; set; } = 1;
}

/// <summary>An active corridor projectile advancing 1 cell per grid beat in an area.</summary>
public sealed class MapProjectile
{
    public required string Id { get; init; }

    public required Definition Area { get; init; }

    public int X { get; set; }

    public int Y { get; set; }

    public Facing Direction { get; init; }

    public bool FromParty { get; init; }

    public required string SourceName { get; init; }

    public required Definition Action { get; init; }

    public required string UseName { get; init; }

    public Definition? Spell { get; init; }

    public string? FromItem { get; init; }

    /// <summary>Launched use parameters preserved independently of later equipment swaps or unequipping.</summary>
    public IReadOnlyDictionary<string, CompiledExpression> Parameters { get; init; } =
        new Dictionary<string, CompiledExpression>(StringComparer.Ordinal);

    /// <summary>Authored definition/path provenance for <see cref="Parameters"/>, persisted across saves.</summary>
    public IReadOnlyDictionary<string, ParameterSource> ParameterSources { get; init; } =
        new Dictionary<string, ParameterSource>(StringComparer.Ordinal);

    /// <summary>Party member reference that fired this projectile when <see cref="FromParty"/> is true (survives party reorder).</summary>
    public Character? ShooterCharacter { get; init; }

    /// <summary>Hostile area actor ID that fired this projectile when <see cref="FromParty"/> is false.</summary>
    public string? ShooterActorId { get; init; }

    /// <summary>0-based hostile pack member slot that fired this projectile when <see cref="FromParty"/> is false.</summary>
    public int? ShooterMemberSlot { get; init; }

    /// <summary>Monster definition of the hostile shooter (preserved even if the shooter falls before impact).</summary>
    public Definition? ShooterMonster { get; init; }

    public int RangeLeft { get; set; }

    public Definition? Sprite { get; init; }
}

/// <summary>Everything about a campaign in progress: the one mutable owner of play state.</summary>
public sealed class CampaignState
{
    public required Definition Campaign { get; init; }

    /// <summary>The registered domains' state (the vault's, a baked domain's), saved section by section.</summary>
    public required DomainState Domains { get; set; }

    /// <summary>The seed every command's dice derive from.</summary>
    public required ulong Seed { get; init; }

    public required Definition Area { get; set; }

    /// <summary>
    /// Areas this campaign generated, in the order it made them. A save keeps
    /// each one's generator, instance and parameters, and loading makes them again.
    /// </summary>
    public List<Generation.GeneratedArea> Generated { get; } = [];

    public int X { get; set; }

    public int Y { get; set; }

    public Facing Facing { get; set; }

    public List<Character> Party { get; } = [];

    /// <summary>NPCs currently outside the party; the same character moves between these two lists.</summary>
    public List<Character> AbsentNpcs { get; } = [];

    /// <summary>Reserve adventurers waiting at the campaign's town tavern, available to add or swap into the active party.</summary>
    public List<Character> Roster { get; } = [];

    /// <summary>Characters left stranded/fallen at dungeon coordinates after a non-fatal party wipe.</summary>
    public List<StrandedCharacter> Stranded { get; } = [];

    /// <summary>The party's shared pack; empty when the campaign gives each member their own (<see cref="Character.Pack"/>).</summary>
    public Pack Inventory { get; } = new();

    /// <summary>All items currently owned by the party: in packs and equipped.</summary>
    public IEnumerable<Definition> CarriedItems => CarriedCopies.Select(copy => copy.Item);

    /// <summary>Every item copy the party carries: the shared inventory, then each member's pack and equipment.</summary>
    public IEnumerable<ItemCopy> CarriedCopies => Inventory.Copies.Concat(Party.SelectMany(character => character.Pack.Copies.Concat(character.Equipment.Copies)));

    public Dictionary<string, Value> Variables { get; } = [];

    /// <summary>Values of area-scoped variables, keyed by each area's qualified ID.</summary>
    public Dictionary<string, Dictionary<string, Value>> AreaVariables { get; } = [];

    /// <summary>Secret doors discovered by search, keyed by area qualified ID and canonical map edge.</summary>
    public HashSet<string> FoundSecrets { get; } = [];

    /// <summary>Illusory walls discovered by walking or throwing through them, keyed by area qualified ID and canonical map edge.</summary>
    public HashSet<string> FoundIllusions { get; } = [];

    /// <summary>Doors opened by a key, check or event, keyed by area qualified ID and canonical map edge.</summary>
    public HashSet<string> OpenedDoors { get; } = [];

    /// <summary>Weighted pressure-plate triggers currently held down, as "module:area@trigger:index".</summary>
    public HashSet<string> PressedTriggers { get; } = new(StringComparer.Ordinal);

    /// <summary>Persistent item stacks resting on dungeon floor cells across areas.</summary>
    public List<FloorItem> FloorItems { get; } = [];

    /// <summary>Wall or barrier cells opened by puzzle-room floor triggers, as "module:area@x,y".</summary>
    public HashSet<string> OpenedCells { get; } = new(StringComparer.Ordinal);

    /// <summary>Normally passable cells closed by reversible floor triggers, as "module:area@x,y".</summary>
    public HashSet<string> ClosedCells { get; } = new(StringComparer.Ordinal);

    /// <summary>Cells revealed by the party's Fog of War exploration history, as "module:area@x,y".</summary>
    public HashSet<string> ExploredCells { get; } = new(StringComparer.Ordinal);

    public string CellKey(Definition area, int x, int y) => $"{area.QualifiedId}@{x},{y}";

    /// <summary>Returns all explored cell coordinates recorded for <paramref name="area"/>.</summary>
    public HashSet<(int X, int Y)> ExploredCellsIn(Definition area)
    {
        HashSet<(int X, int Y)> coords = [];
        if (ExploredCells.Count == 0)
        {
            return coords;
        }

        string prefix = $"{area.QualifiedId}@";
        foreach (string key in ExploredCells)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            ReadOnlySpan<char> rest = key.AsSpan(prefix.Length);
            int comma = rest.IndexOf(',');
            if (comma > 0
                && int.TryParse(rest[..comma], out int x)
                && int.TryParse(rest[(comma + 1)..], out int y))
            {
                coords.Add((x, y));
            }
        }

        return coords;
    }

    public bool HasOpenedCellsIn(Definition area)
    {
        if (OpenedCells.Count == 0)
        {
            return false;
        }

        string prefix = $"{area.QualifiedId}@";
        return OpenedCells.Any(key => key.StartsWith(prefix, StringComparison.Ordinal));
    }

    public bool HasClosedCellsIn(Definition area)
    {
        if (ClosedCells.Count == 0)
        {
            return false;
        }

        string prefix = $"{area.QualifiedId}@";
        return ClosedCells.Any(key => key.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>Values for an area, created by campaign start or save loading.</summary>
    public Dictionary<string, Value> ValuesFor(Definition area)
    {
        if (!AreaVariables.TryGetValue(area.QualifiedId, out Dictionary<string, Value>? values))
        {
            values = [];
            AreaVariables[area.QualifiedId] = values;
        }

        return values;
    }

    public string EdgeKey(Definition area, AreaEdge edge) => $"{area.QualifiedId}|{edge.Canonical.Key}";

    /// <summary>Once-only triggers that have run, as "module:area@x,y".</summary>
    public HashSet<string> Fired { get; } = [];

    /// <summary>A menu waiting for a choice.</summary>
    public Definition? PendingMenu { get; set; }

    /// <summary>A keyword/topic dialogue event waiting for <c>ask &lt;keyword&gt;</c> or <c>bye</c>.</summary>
    public Definition? PendingAsk { get; set; }

    /// <summary>Topic keywords unlocked during the active <see cref="PendingAsk"/> conversation (in discovery order).</summary>
    public List<string> DiscoveredAskKeywords { get; } = [];

    /// <summary>Current positions of moving/wandering area actors, keyed by area qualified ID then actor ID.</summary>
    public Dictionary<string, Dictionary<string, (int X, int Y)>> ActorPositions { get; } = new(StringComparer.Ordinal);

    /// <summary>Returns the persisted or default starting position of an area actor.</summary>
    public (int X, int Y) ActorPositionOf(Definition area, string actorId, int defaultX, int defaultY)
    {
        return ActorPositions.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? positions)
            && positions.TryGetValue(actorId, out (int X, int Y) pos)
            ? pos
            : (defaultX, defaultY);
    }

    /// <summary>Updates the persisted position of an area actor.</summary>
    public void SetActorPosition(Definition area, string actorId, int x, int y)
    {
        if (!ActorPositions.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? positions))
        {
            positions = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
            ActorPositions[area.QualifiedId] = positions;
        }

        positions[actorId] = (x, y);
    }

    /// <summary>Current patrol waypoint indices for patrolling area actors, keyed by area qualified ID then actor ID.</summary>
    public Dictionary<string, Dictionary<string, int>> ActorWaypoints { get; } = new(StringComparer.Ordinal);

    /// <summary>Returns the persisted or initial (0) waypoint index of a patrolling area actor.</summary>
    public int ActorWaypointOf(Definition area, string actorId)
    {
        return ActorWaypoints.TryGetValue(area.QualifiedId, out Dictionary<string, int>? waypoints)
            && waypoints.TryGetValue(actorId, out int index)
            ? index
            : 0;
    }

    /// <summary>Updates the persisted waypoint index of a patrolling area actor.</summary>
    public void SetActorWaypoint(Definition area, string actorId, int index)
    {
        if (!ActorWaypoints.TryGetValue(area.QualifiedId, out Dictionary<string, int>? waypoints))
        {
            waypoints = new Dictionary<string, int>(StringComparer.Ordinal);
            ActorWaypoints[area.QualifiedId] = waypoints;
        }

        waypoints[actorId] = index;
    }

    /// <summary>Last settled scheduled station <c>(HomeX, HomeY)</c> for scheduled actors, keyed by area qualified ID then actor ID.</summary>
    public Dictionary<string, Dictionary<string, (int X, int Y)>> ActorStations { get; } = new(StringComparer.Ordinal);

    /// <summary>Returns the settled scheduled station of an area actor, or <see langword="null"/> if none is recorded or the actor is in transit.</summary>
    public (int X, int Y)? ActorStationOf(Definition area, string actorId)
    {
        return ActorStations.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? stations)
            && stations.TryGetValue(actorId, out (int X, int Y) station)
            ? station
            : null;
    }

    /// <summary>Records the settled scheduled station of an area actor.</summary>
    public void SetActorStation(Definition area, string actorId, int x, int y)
    {
        if (!ActorStations.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? stations))
        {
            stations = new Dictionary<string, (int X, int Y)>(StringComparer.Ordinal);
            ActorStations[area.QualifiedId] = stations;
        }

        stations[actorId] = (x, y);
    }

    /// <summary>Clears the settled scheduled station of an area actor while it is in transit to a new station.</summary>
    public void ClearActorStation(Definition area, string actorId)
    {
        if (ActorStations.TryGetValue(area.QualifiedId, out Dictionary<string, (int X, int Y)>? stations))
        {
            stations.Remove(actorId);
            if (stations.Count == 0)
            {
                ActorStations.Remove(area.QualifiedId);
            }
        }
    }

    /// <summary>Live combatant state for hostile on-map actors, keyed by area qualified ID then actor ID.</summary>
    public Dictionary<string, Dictionary<string, ActorCombatantState>> ActorCombatants { get; } = new(StringComparer.Ordinal);

    /// <summary>Returns the persisted combatant state for a hostile area actor, or <see langword="null"/> if uninitialized.</summary>
    public ActorCombatantState? ActorCombatantOf(Definition area, string actorId)
    {
        return ActorCombatants.TryGetValue(area.QualifiedId, out Dictionary<string, ActorCombatantState>? map)
            && map.TryGetValue(actorId, out ActorCombatantState? state)
            ? state
            : null;
    }

    /// <summary>Stores the live combatant state for a hostile area actor.</summary>
    public void SetActorCombatant(Definition area, string actorId, ActorCombatantState combatantState)
    {
        if (!ActorCombatants.TryGetValue(area.QualifiedId, out Dictionary<string, ActorCombatantState>? map))
        {
            map = new Dictionary<string, ActorCombatantState>(StringComparer.Ordinal);
            ActorCombatants[area.QualifiedId] = map;
        }

        map[actorId] = combatantState;
    }

    /// <summary>A member-selected check event waiting for the player to choose an active party member.</summary>
    public Definition? PendingCheck { get; set; }

    /// <summary>A member-selected pay event waiting for the player to choose an active party member.</summary>
    public Definition? PendingPay { get; set; }

    /// <summary>1-based active party member index last chosen or checked, read by downstream <c>"member": "selected"</c> effects/checks.</summary>
    public int? SelectedMember { get; set; }

    /// <summary>Loot tables deferred from a won combat event with <c>defer_loot: true</c> until a downstream treasure event claims them.</summary>
    public List<Definition> PendingLootTables { get; } = [];

    /// <summary>Queued follow-up events (such as remaining encounter-trigger events and post-combat outcome continuations) waiting for the current interactive pause to finish.</summary>
    public List<Definition> PendingEvents { get; } = [];

    /// <summary>A shop waiting for buy, sell or leave.</summary>
    public Definition? PendingShop { get; set; }

    public Definition? PendingTemple { get; set; }

    public Definition? PendingTraining { get; set; }

    public Definition? PendingTavern { get; set; }

    /// <summary>The event currently suspended by a live combat, if any.</summary>
    public PendingCombatState? PendingCombat { get; set; }

    /// <summary>Fictional campaign time in days, advanced by authored training and rest.</summary>
    public decimal ElapsedDays { get; set; }

    /// <summary>Total exploration steps taken across areas, used for step-duration conditions and wandering checks.</summary>
    public long ElapsedSteps { get; set; }

    /// <summary>Grid beats (each a real-time clock's <c>tick_ms</c>) run in this campaign.</summary>
    public long ElapsedTicks { get; set; }

    /// <summary>The fixed-step game clock: steps run so far and the time toward the next.</summary>
    public KernelClock Clock { get; set; } = new(KernelClock.DefaultStepMs);

    /// <summary>Monotonic sequence for deterministic on-map projectile IDs.</summary>
    public long ProjectileSequence { get; set; }

    /// <summary>Per-character integer action cooldowns (in grid beats), preserved across party reorders.</summary>
    public Dictionary<Character, int> MemberCooldowns { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>Active on-map corridor projectiles currently in flight.</summary>
    public List<MapProjectile> Projectiles { get; } = [];

    public int CooldownOf(Character character) => MemberCooldowns.TryGetValue(character, out int cd) && cd > 0 ? cd : 0;

    public void SetCooldown(Character character, int ticks)
    {
        if (ticks <= 0)
        {
            MemberCooldowns.Remove(character);
        }
        else
        {
            MemberCooldowns[character] = ticks;
        }
    }

    /// <summary>The picture the latest event showed, until the party moves or another replaces it.</summary>
    public Definition? Picture { get; set; }

    /// <summary>The current text event's member-specific presentation alternatives.</summary>
    public Definition? ViewEvent { get; set; }

    /// <summary>
    /// The member whose view was selected in this running session. This is a
    /// transient object reference, deliberately omitted from saves; a player
    /// can select the member again after loading.
    /// </summary>
    public Character? ViewedCharacter { get; set; }

    /// <summary>The music playing: the latest event's that named some.</summary>
    public Definition? Music { get; set; }

    public bool Ended { get; set; }

    /// <summary>Commands taken so far; command n rolls on random scope tales.play.n.</summary>
    public int Commands { get; set; }

    /// <summary>Monotonic identity for each combat started by this campaign.</summary>
    public long CombatSequence { get; set; }
}
