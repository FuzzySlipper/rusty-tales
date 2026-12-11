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

/// <summary>One monster member: of an on-map hostile actor's pack, or of a tactical body.</summary>
public sealed class ActorCombatantMember
{
    public required string Name { get; init; }

    /// <summary>Its tracks, conditions, timers and casts left, which on-map combat acts on directly.</summary>
    public DurableCombatantState State { get; init; } = new();

    public bool Defeated
    {
        get => State.Defeated;
        set => State.Defeated = value;
    }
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

/// <summary>Everything about a campaign in progress: the one mutable owner of play state.</summary>
public sealed class CampaignState
{
    public required Definition Campaign { get; init; }

    /// <summary>The registered domains' state (the vault's, a baked domain's), saved section by section.</summary>
    public required DomainState Domains { get; set; }

    /// <summary>The seed every command's dice derive from.</summary>
    public required ulong Seed { get; init; }

    /// <summary>Where the party stands (<see cref="RustyTales.Core.Domains.GridWorldDomain"/>); an unsaved position without that domain.</summary>
    public RustyTales.Core.Domains.GridPosition Position => RustyTales.Core.Domains.GridWorldDomain.Find(Domains) ?? _noPosition;

    private readonly RustyTales.Core.Domains.GridPosition _noPosition = new();

    /// <summary>The area the party is in. Set it after <see cref="Domains"/>, which holds it.</summary>
    public Definition Area
    {
        get => Position.Area ?? throw new InvalidOperationException("The campaign has not placed the party in an area yet.");
        set => Position.Area = value;
    }

    /// <summary>
    /// Areas this campaign generated, in the order it made them. A save keeps
    /// each one's generator, instance and parameters, and loading makes them again.
    /// </summary>
    public List<Generation.GeneratedArea> Generated => RustyTales.Core.Domains.GenerationDomain.Find(Domains) ?? _noGenerated;

    // Without the generation domain the campaign makes no areas.
    private readonly List<Generation.GeneratedArea> _noGenerated = [];

    public int X
    {
        get => Position.X;
        set => Position.X = value;
    }

    public int Y
    {
        get => Position.Y;
        set => Position.Y = value;
    }

    public Facing Facing
    {
        get => Position.Facing;
        set => Position.Facing = value;
    }

    /// <summary>The campaign's characters (<see cref="RustyTales.Core.Domains.PartyDomain"/>); an unsaved, empty party without that domain.</summary>
    public RustyTales.Core.Domains.CampaignParty Characters => RustyTales.Core.Domains.PartyDomain.Find(Domains) ?? _noParty;

    // Without the party domain the campaign has no characters; NewState refuses any.
    private readonly RustyTales.Core.Domains.CampaignParty _noParty = new();

    public List<Character> Party => Characters.Members;

    /// <summary>NPCs currently outside the party; the same character moves between these two lists.</summary>
    public List<Character> AbsentNpcs => Characters.AbsentNpcs;

    /// <summary>Reserve adventurers waiting at the campaign's town tavern, available to add or swap into the active party.</summary>
    public List<Character> Roster => Characters.Roster;

    /// <summary>Characters left stranded/fallen at dungeon coordinates after a non-fatal party wipe.</summary>
    public List<StrandedCharacter> Stranded => Characters.Stranded;

    /// <summary>The party's shared pack; empty when the campaign gives each member their own (<see cref="Character.Pack"/>).</summary>
    public Pack Inventory => RustyTales.Core.Domains.PackDomain.Find(Domains)?.Pack ?? _noSharedPack;

    // Without the pack domain members carry their own packs (PackRules.Of), so this stays empty.
    private readonly Pack _noSharedPack = new();

    /// <summary>All items currently owned by the party: in packs and equipped.</summary>
    public IEnumerable<Definition> CarriedItems => CarriedCopies.Select(copy => copy.Item);

    /// <summary>Every item copy the party carries: the shared inventory, then each member's pack and equipment.</summary>
    public IEnumerable<ItemCopy> CarriedCopies => Inventory.Copies.Concat(Party.SelectMany(character => character.Pack.Copies.Concat(character.Equipment.Copies)));

    /// <summary>The variables' values (<see cref="RustyTales.Core.Domains.VariablesDomain"/>); unsaved values without that domain.</summary>
    public RustyTales.Core.Domains.VariableValues Values => RustyTales.Core.Domains.VariablesDomain.Find(Domains) ?? _noValues;

    private readonly RustyTales.Core.Domains.VariableValues _noValues = new();

    public Dictionary<string, Value> Variables => Values.Campaign;

    /// <summary>Values of area-scoped variables, keyed by each area's qualified ID.</summary>
    public Dictionary<string, Dictionary<string, Value>> AreaVariables => Values.Areas;

    /// <summary>The world features' state (<see cref="RustyTales.Core.Domains.FeaturesDomain"/>): what the party found, opened, dropped and explored.</summary>
    public RustyTales.Core.Domains.FeatureState Features => RustyTales.Core.Domains.FeaturesDomain.StateOf(Domains);

    public HashSet<string> FoundSecrets => Features.FoundSecrets;

    public HashSet<string> FoundIllusions => Features.FoundIllusions;

    public HashSet<string> OpenedDoors => Features.OpenedDoors;

    public HashSet<string> PressedTriggers => Features.PressedTriggers;

    public List<FloorItem> FloorItems => Features.FloorItems;

    public HashSet<string> OpenedCells => Features.OpenedCells;

    public HashSet<string> ClosedCells => Features.ClosedCells;

    public HashSet<string> ExploredCells => Features.ExploredCells;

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

    /// <summary>The event chain's saved state (<see cref="RustyTales.Core.Domains.EventsDomain"/>); unsaved without that domain.</summary>
    public RustyTales.Core.Domains.ChainState Events => RustyTales.Core.Domains.EventsDomain.Find(Domains) ?? _noEvents;

    // Without the events domain the chain still runs; what fired and what it showed are not saved.
    private readonly RustyTales.Core.Domains.ChainState _noEvents = new();

    /// <summary>Once-only triggers that have run, as "module:area@x,y".</summary>
    public HashSet<string> Fired => Events.Fired;

    /// <summary>Where the event chain waits for a choice (<see cref="RustyTales.Core.Domains.ChoicesDomain"/>); never waiting without that domain.</summary>
    public RustyTales.Core.Domains.ChainChoice Choice => RustyTales.Core.Domains.ChoicesDomain.Find(Domains) ?? _noChoice;

    // Without the choices domain no menu or pay runs, and a check never waits for a member.
    private readonly RustyTales.Core.Domains.ChainChoice _noChoice = new();

    /// <summary>A menu waiting for a choice.</summary>
    public Definition? PendingMenu
    {
        get => Choice.Menu;
        set => Choice.Menu = value;
    }

    /// <summary>The open conversation (<see cref="RustyTales.Core.Domains.InteractionDomain"/>); never open without that domain.</summary>
    public RustyTales.Core.Domains.AskWait Ask => RustyTales.Core.Domains.InteractionDomain.Find(Domains) ?? _noAsk;

    // Without the interaction domain no ask event runs, so no conversation opens.
    private readonly RustyTales.Core.Domains.AskWait _noAsk = new();

    /// <summary>A keyword/topic dialogue event waiting for <c>ask &lt;keyword&gt;</c> or <c>bye</c>.</summary>
    public Definition? PendingAsk
    {
        get => Ask.Event;
        set => Ask.Event = value;
    }

    /// <summary>Topic keywords unlocked during the active <see cref="PendingAsk"/> conversation (in discovery order).</summary>
    public List<string> DiscoveredAskKeywords => Ask.Keywords;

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
    /// <remarks>Held and saved by the <see cref="RustyTales.Core.Domains.CombatantsDomain"/> state section.</remarks>
    public Dictionary<string, Dictionary<string, ActorCombatantState>> ActorCombatants => RustyTales.Core.Domains.CombatantsDomain.StateOf(Domains).Actors;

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
    public Definition? PendingCheck
    {
        get => Choice.Check;
        set => Choice.Check = value;
    }

    /// <summary>A member-selected pay event waiting for the player to choose an active party member.</summary>
    public Definition? PendingPay
    {
        get => Choice.Pay;
        set => Choice.Pay = value;
    }

    /// <summary>1-based active party member index last chosen or checked, read by downstream <c>"member": "selected"</c> effects/checks.</summary>
    public int? SelectedMember
    {
        get => Characters.Selected;
        set => Characters.Selected = value;
    }

    /// <summary>Loot tables deferred from a won combat event with <c>defer_loot: true</c> until a downstream treasure event claims them.</summary>
    public List<Definition> PendingLootTables => RustyTales.Core.Domains.LootDomain.Find(Domains)?.Tables ?? _noLoot;

    // Without the loot domain there are no loot tables to owe, so this stays empty.
    private readonly List<Definition> _noLoot = [];

    /// <summary>Queued follow-up events (such as remaining encounter-trigger events and post-combat outcome continuations) waiting for the current interactive pause to finish.</summary>
    public List<Definition> PendingEvents => Events.Pending;

    /// <summary>The fight waiting for a command, saved in the combat section; null without the combat domain.</summary>
    public PendingCombatState? PendingCombat
    {
        get => RustyTales.Core.Domains.CombatDomain.Find(Domains)?.Pending;
        set
        {
            if (value is not null || RustyTales.Core.Domains.CombatDomain.Find(Domains) is not null)
            {
                RustyTales.Core.Domains.CombatDomain.StateOf(Domains).Pending = value;
            }
        }
    }

    /// <summary>The campaign's time (<see cref="RustyTales.Core.Domains.ClockDomain"/>); unsaved time without that domain.</summary>
    public RustyTales.Core.Domains.CampaignTime Time => RustyTales.Core.Domains.ClockDomain.Find(Domains) ?? _noTime;

    private readonly RustyTales.Core.Domains.CampaignTime _noTime = new();

    /// <summary>Fictional campaign time in days, advanced by authored training and rest.</summary>
    public decimal ElapsedDays
    {
        get => Time.Days;
        set => Time.Days = value;
    }

    /// <summary>Total exploration steps taken across areas, used for step-duration conditions and wandering checks.</summary>
    public long ElapsedSteps
    {
        get => Time.Steps;
        set => Time.Steps = value;
    }

    /// <summary>The fixed-step game clock: steps run so far and the time toward the next.</summary>
    public KernelClock Clock
    {
        get => Time.Clock;
        set => Time.Clock = value;
    }

    /// <summary>The picture the latest event showed, until the party moves or another replaces it.</summary>
    public Definition? Picture
    {
        get => Events.Picture;
        set => Events.Picture = value;
    }

    /// <summary>The current text event's member-specific presentation alternatives.</summary>
    public Definition? ViewEvent
    {
        get => Events.ViewEvent;
        set => Events.ViewEvent = value;
    }

    /// <summary>
    /// The member whose view was selected in this running session. This is a
    /// transient object reference, deliberately omitted from saves; a player
    /// can select the member again after loading.
    /// </summary>
    public Character? ViewedCharacter { get; set; }

    /// <summary>The music playing: the latest event's that named some.</summary>
    public Definition? Music
    {
        get => Events.Music;
        set => Events.Music = value;
    }

    public bool Ended { get; set; }

    /// <summary>Commands taken so far; command n rolls on random scope tales.play.n.</summary>
    public int Commands { get; set; }

}
