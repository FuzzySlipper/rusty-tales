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

/// <summary>An item stack resting on a dungeon floor cell or continuous 3D world point (persisted across saves).</summary>
public sealed class FloorItem
{
    public required Definition Area { get; init; }

    public int X { get; set; }

    public int Y { get; set; }

    /// <summary>Optional continuous 3D world coordinates (Tales axes: X east, Y south, Z up); null uses cell center.</summary>
    public double? WorldX { get; set; }

    public double? WorldY { get; set; }

    public double? WorldZ { get; set; }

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

    /// <summary>Active overhead mount or vehicle (null when on foot), persisted in the <c>position</c> save section.</summary>
    public Definition? Transport
    {
        get => Position.Transport;
        set => Position.Transport = value;
    }

    /// <summary>The campaign's characters (<see cref="RustyTales.Core.Domains.PartyDomain"/>); an unsaved, empty party without that domain.</summary>
    public RustyTales.Core.Domains.CampaignParty Characters => RustyTales.Core.Domains.PartyDomain.Find(Domains) ?? _noParty;

    // Without the party domain the campaign has no characters; NewState refuses any.
    private readonly RustyTales.Core.Domains.CampaignParty _noParty = new();

    /// <summary>The characters the player controls: their party's members, or the one character they play.</summary>
    public CharacterList Party => Characters.Members;

    /// <summary>The characters who wait at the campaign's tavern for the player's party to take them along.</summary>
    public IReadOnlyList<Character> Roster => Characters.Roster;

    /// <summary>The characters a non-fatal party wipe left where they fell, awaiting recovery; each one's own position says where.</summary>
    public IReadOnlyList<Character> Stranded => Characters.Stranded;

    /// <summary>The party's shared pack; empty when the campaign gives each member their own (<see cref="Character.Pack"/>).</summary>
    public Pack Inventory => RustyTales.Core.Domains.PackDomain.Find(Domains)?.Pack ?? _noSharedPack;

    // Without the pack domain members carry their own packs (PackRules.Of), so this stays empty.
    private readonly Pack _noSharedPack = new();

    /// <summary>All items currently owned by the party: in packs and equipped.</summary>
    public IEnumerable<Definition> CarriedItems => CarriedCopies.Select(copy => copy.Item);

    /// <summary>Every item copy the party carries (including items inside nested containers): the shared inventory, then each member's pack and equipment.</summary>
    public IEnumerable<ItemCopy> CarriedCopies => Inventory.Copies
        .Concat(Party.SelectMany(character => character.Pack.Copies.Concat(character.Equipment.Copies)))
        .SelectMany(copy => copy.AllCopiesRecursive());

    /// <summary>The variables' values (<see cref="RustyTales.Core.Domains.VariablesDomain"/>); unsaved values without that domain.</summary>
    public RustyTales.Core.Domains.VariableValues Values => RustyTales.Core.Domains.VariablesDomain.Find(Domains) ?? _noValues;

    private readonly RustyTales.Core.Domains.VariableValues _noValues = new();

    public Dictionary<string, Value> Variables => Values.Campaign;

    /// <summary>Values of area-scoped variables, keyed by each area's qualified ID.</summary>
    public Dictionary<string, Dictionary<string, Value>> AreaVariables => Values.Areas;

    /// <summary>The world features' state (<see cref="RustyTales.Core.Domains.FeaturesDomain"/>): what the party found, opened, dropped and explored; unsaved without that domain.</summary>
    public RustyTales.Core.Domains.FeatureState Features => Domains.Find(RustyTales.Core.Domains.FeaturesDomain.Section) ?? _noFeatures;

    private readonly RustyTales.Core.Domains.FeatureState _noFeatures = new();

    public HashSet<string> FoundSecrets => Features.FoundSecrets;

    public HashSet<string> FoundIllusions => Features.FoundIllusions;

    public HashSet<string> OpenedDoors => Features.OpenedDoors;

    public HashSet<string> PressedTriggers => Features.PressedTriggers;

    public List<FloorItem> FloorItems => Features.FloorItems;

    public HashSet<string> OpenedCells => Features.OpenedCells;

    public HashSet<string> ClosedCells => Features.ClosedCells;

    /// <summary>Runtime tilemap cell overrides applied by <c>set_tile</c>/<c>set_tiles</c>, as "module:area@x,y" -> glyph.</summary>
    public Dictionary<string, char> TileOverrides => Features.TileOverrides;

    /// <summary>Whether <see cref="TileOverrides"/> has any entries for <paramref name="area"/>.</summary>
    public bool HasTileOverridesIn(Definition area)
    {
        if (TileOverrides.Count == 0)
        {
            return false;
        }

        string prefix = $"{area.QualifiedId}@";
        return TileOverrides.Keys.Any(key => key.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>Returns the runtime tile override glyph at (<paramref name="x"/>, <paramref name="y"/>) in <paramref name="area"/>, if any.</summary>
    public bool TryGetTileOverride(Definition area, int x, int y, out char glyph)
    {
        if (TileOverrides.Count == 0)
        {
            glyph = default;
            return false;
        }

        return TileOverrides.TryGetValue(CellKey(area, x, y), out glyph);
    }

    /// <summary>Collects all runtime tile overrides for <paramref name="area"/> keyed by cell coordinate, or <see langword="null"/> if none.</summary>
    public Dictionary<(int X, int Y), char>? TileOverridesIn(Definition area)
    {
        if (TileOverrides.Count == 0)
        {
            return null;
        }

        string prefix = $"{area.QualifiedId}@";
        Dictionary<(int X, int Y), char>? result = null;
        foreach ((string key, char glyph) in TileOverrides)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            ReadOnlySpan<char> rest = key.AsSpan(prefix.Length);
            int comma = rest.IndexOf(',');
            if (comma > 0
                && int.TryParse(rest[..comma], out int cx)
                && int.TryParse(rest[(comma + 1)..], out int cy))
            {
                result ??= [];
                result[(cx, cy)] = glyph;
            }
        }

        return result;
    }

    /// <summary>Runtime edge-wall rewrites applied by <c>set_walls</c>, as "module:area|x,y,facing" -> <see cref="Edge"/>.</summary>
    public Dictionary<string, Edge> EdgeOverrides => Features.EdgeOverrides;

    /// <summary>Whether <see cref="EdgeOverrides"/> has any entries for <paramref name="area"/>.</summary>
    public bool HasEdgeOverridesIn(Definition area)
    {
        if (EdgeOverrides.Count == 0)
        {
            return false;
        }

        string prefix = $"{area.QualifiedId}|";
        return EdgeOverrides.Keys.Any(key => key.StartsWith(prefix, StringComparison.Ordinal));
    }

    public HashSet<string> ExploredCells => Features.ExploredCells;

    public string CellKey(Definition area, int x, int y) => $"{area.QualifiedId}@{x},{y}";

    /// <summary>Returns all explored cell coordinates recorded for <paramref name="area"/>.</summary>
    public IReadOnlySet<(int X, int Y)> ExploredCellsIn(Definition area) => Features.ExploredCoordsFor(area.QualifiedId);

    /// <summary>Records one explored cell in <paramref name="area"/>.</summary>
    internal void RecordExploredCell(Definition area, int x, int y) => Features.AddExploredCell(area.QualifiedId, x, y);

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

    private static readonly IReadOnlyDictionary<string, Value> EmptyAreaValues = new Dictionary<string, Value>(StringComparer.Ordinal);

    /// <summary>Read-only lookup of area variables without creating state for unvisited areas (#12014).</summary>
    public IReadOnlyDictionary<string, Value> ReadValuesFor(Definition area, RuleSet rules)
    {
        if (AreaVariables.TryGetValue(area.QualifiedId, out Dictionary<string, Value>? values))
        {
            return values;
        }

        if (rules.AreaVariables.Count == 0)
        {
            return EmptyAreaValues;
        }

        Evaluator evaluator = new(rules, null);
        Dictionary<string, Value> defaults = new(StringComparer.Ordinal);
        foreach (Definition variable in rules.AreaVariables.Values)
        {
            defaults[variable.Id] = CampaignRunner.Located(variable, "$.initial", () => evaluator.Evaluate(rules.Expression(variable, "$.initial"), null, null));
        }

        return defaults;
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

    /// <summary>A typed-answer prompt event waiting for <c>answer &lt;text&gt;</c> or <c>cancel</c>.</summary>
    public Definition? PendingPrompt
    {
        get => Choice.Prompt;
        set => Choice.Prompt = value;
    }

    /// <summary>1-based active party member index last chosen or checked, read by downstream <c>"member": "selected"</c> effects/checks.</summary>
    public int? SelectedMember
    {
        get => Characters.Selected;
        set => Characters.Selected = value;
    }

    /// <summary>Loot tables deferred from a won combat event with <c>defer_loot: true</c> until a downstream treasure event claims them.</summary>
    public List<Definition> PendingLootTables => RustyTales.Core.Domains.LootDomain.Find(Domains)?.Tables ?? _noLoot;

    /// <summary>Recoverable item copies (for example dropped thrown weapons) deferred from a won combat until a downstream treasure event claims them.</summary>
    public List<ItemCopy> PendingLootItems => RustyTales.Core.Domains.LootDomain.Find(Domains)?.Items ?? _noLootItems;

    /// <summary>Clears both deferred combat loot tables and deferred combat dropped items together.</summary>
    public void ClearPendingLoot()
    {
        PendingLootTables.Clear();
        PendingLootItems.Clear();
    }

    // Without the loot domain there are no loot tables or deferred drops to owe, so these stay empty.
    private readonly List<Definition> _noLoot = [];
    private readonly List<ItemCopy> _noLootItems = [];

    /// <summary>Queued follow-up events (such as remaining encounter-trigger events, queued subroutine calls, and post-combat outcome continuations) waiting for the current interactive pause to finish.</summary>
    public List<RustyTales.Core.Domains.PendingEvent> PendingEvents => Events.Pending;

    /// <summary>LIFO stack of caller continuation events pushed by <c>call</c>/<c>call_event</c>, preserved across waits and saves (#12266).</summary>
    public List<Definition> CallStack => Events.CallStack;

    /// <summary>LIFO stack of active <c>for_each_member</c> loop frames preserved across waits and saves.</summary>
    public List<RustyTales.Core.Domains.MemberLoopFrame> MemberLoops => Events.MemberLoops;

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

    /// <summary>Whether <paramref name="character"/> is in the fight now waiting for a command.</summary>
    public bool IsFighting(RustyTales.Core.Characters.Character character) => PendingCombat?.Participants.Any(fighter => fighter.Id == character.Id) == true;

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

    public long ElapsedTurns
    {
        get => Time.Turns;
        set => Time.Turns = value;
    }

    public long ElapsedPasses
    {
        get => Time.Passes;
        set => Time.Passes = value;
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

    /// <summary>Final outcome narration emitted when <see cref="Ended"/> became true (persisted in saves and projected in observe).</summary>
    public string? EndedText { get; set; }

    /// <summary>Commands taken so far; command n rolls on random scope tales.play.n.</summary>
    public int Commands { get; set; }

}
