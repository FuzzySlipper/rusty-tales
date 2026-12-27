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

/// <summary>
/// Someone standing on an area's map by themselves with the running part of their schedule applied, or a party that
/// travels together there.
/// </summary>
/// <param name="Id">The character's ID, or the party's.</param>
/// <param name="Character">The character, or who leads the party now.</param>
/// <param name="Sprite">The figure it is drawn with, or null when it has none.</param>
/// <param name="HomeX">The cell it keeps to: its schedule's, else where it lives.</param>
/// <param name="Passable">Whether others walk through its cell: it lies there, or stands aside.</param>
public sealed record ActiveActor(
    string Id,
    string Name,
    Characters.Character Character,
    int X,
    int Y,
    Definition? Sprite,
    string Movement,
    Definition? Event,
    int HomeX,
    int HomeY,
    int? Radius = null,
    IReadOnlyList<(int X, int Y)>? Waypoints = null,
    int? ChaseRange = null,
    bool ChaseSight = false,
    bool OnContact = false,
    bool HasSchedule = false,
    int AwarenessRadius = 8,
    string? Faction = null,
    bool IsHostile = false,
    bool Passable = false,
    bool Down = false,
    string BehaviorState = BehaviorCapability.DefaultState,
    int ActsEveryTurns = 1,
    int TurnsUntilAct = 1,
    IReadOnlyList<string>? Tags = null)
{
    /// <summary>What it is following on the map.</summary>
    internal Going Going { get; init; } = null!;

    /// <summary>The party this is, or null for someone alone.</summary>
    public Characters.CharacterParty? Party => Going.Party;

    /// <summary>Whether a tactics body, standing or fallen, is drawn, listed and hit in its place on this map.</summary>
    public bool HasBody { get; init; }

    /// <summary>What players may call it besides its name: the last part of its definition's ID.</summary>
    public string ShortName => (Party is null ? Character.Template : Party.Definition) is Definition definition ? ShortNameOf(definition) : Name;

    internal static string ShortNameOf(Definition definition) => definition.Id[(definition.Id.LastIndexOf('.') + 1)..];

    /// <summary>What it is called where a mover is named: <c>character:&lt;id&gt;</c> or <c>party:&lt;id&gt;</c>.</summary>
    public string Mover => MoverOf(Going);

    internal static string MoverOf(Going going) => going.Party is null ? $"character:{going.Id}" : $"party:{going.Id}";
}

/// <summary>
/// The people who stand on an area's map by themselves (<see cref="ActorsDomain"/>) over the runner: who is there and
/// where, their steps (schedules, wandering, patrols, chasing), <c>on_contact</c>, <c>talk</c>, <c>tick</c> and
/// <c>move_character</c>.
/// </summary>
public sealed partial class AreaActors(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private ActorPlaces Places => ActorsDomain.StateOf(State.Domains);

    /// <summary>
    /// Everyone standing by themselves in <paramref name="area"/> (or the current area), in ID order, then the parties
    /// that travel together there. The player's own who were left stranded wait to be found, and aren't among them.
    /// </summary>
    public IReadOnlyList<ActiveActor> InArea(Definition? area = null)
    {
        Definition here = area ?? State.Area;
        List<ActiveActor> list = [];
        foreach (Going going in GoingAbout(here.QualifiedId))
        {
            if (going.Character.Waits != Characters.Waiting.Rescue)
            {
                list.Add(Describe(going));
            }
        }

        return list;
    }

    /// <summary>The point in the world <paramref name="actor"/> stands at.</summary>
    public (double X, double Y, double Z) PoseOf(ActiveActor actor)
    {
        Whereabouts at = Whereabouts.Of(runner, actor.Going.At);
        return (at.X, at.Y, at.Z);
    }

    /// <summary>The character or party with this ID as it goes about on its own now, wherever that is, or null.</summary>
    internal ActiveActor? Find(string id) =>
        GoingOf(id) is Going going && going.Character.Waits != Characters.Waiting.Rescue ? Describe(going) : null;

    private ActiveActor Describe(Going going)
    {
        Characters.Character character = going.Character;
        CharacterBehavior state = BehaviorCapability.Of(character);
        bool down = character.HasVitals && Combat.DefeatedRule.Holds(runner.Rules, character);
        bool Has(string name, out JsonElement value) => going.Field(name, out value, out _);
        int? Whole(string name) => Has(name, out JsonElement value) ? value.GetInt32() : null;
        bool Holds(string name) => Has(name, out JsonElement value) && value.GetBoolean();
        return new ActiveActor(
            going.Id,
            going.Party?.Name ?? character.Name,
            character,
            going.At.X,
            going.At.Y,
            SpriteOf(going, state),
            down ? "still" : going.After is not null ? "follow" : Has("movement", out JsonElement movement) ? movement.GetString()! : "still",
            down ? null : TalkOf(going),
            (going.Anchor ?? going.At).X,
            (going.Anchor ?? going.At).Y,
            Whole("radius"),
            Has("waypoints", out JsonElement waypoints) ? [.. waypoints.EnumerateArray().Select(point => (point[0].GetInt32(), point[1].GetInt32()))] : [],
            Whole("chase_range"),
            Holds("chase_sight"),
            !down && (OfParty("on_contact") is JsonElement contact ? contact.GetBoolean() : Holds("on_contact")),
            !down && going.Party is null && going.After is null && going.Routine is { Slots.Count: > 0 },
            down ? 0 : Math.Max(0, Whole("awareness_radius") ?? Witnesses.DefaultAwareness),
            Faction: character.Faction,
            IsHostile: !down && IsHostileToPlayer(going),
            Passable: down || (state.Passable ?? (going.After is not null || Holds("passable"))),
            Down: down,
            BehaviorState: state.State,
            ActsEveryTurns: state.ActsEveryTurns,
            TurnsUntilAct: state.TurnsUntilAct ?? state.ActsEveryTurns,
            Tags: [.. character.Tags.Order(StringComparer.Ordinal)])
        {
            Going = going,
            HasBody = Tactics.TacticsDomain.Find(State.Domains)?.HasBody(going.At.Area.QualifiedId, going.Id) == true,
        };

        JsonElement? OfParty(string field) => going.Party?.Definition is Definition party && party.Json.TryGetProperty(field, out JsonElement value) ? value : null;
    }

    /// <summary>Whether anyone up in who goes about there is hostile to one of the player's characters. Only someone with a faction or attitudes of their own can be.</summary>
    private bool IsHostileToPlayer(Going going)
    {
        CampaignContext context = new(runner, null, []);
        return (going.Party?.Members ?? (IEnumerable<Characters.Character>)[going.Character])
            .Where(who => who.Attitudes.Count > 0 || who.Faction is not null)
            .Any(who => State.Party.Any(mine => Tactics.AttitudeScripts.Between(context, who, mine) == Characters.Attitude.Hostile)
                && !(who.HasVitals && Combat.DefeatedRule.Holds(runner.Rules, who)));
    }

    /// <summary>What talking to it runs: the running part of its schedule's, else its own.</summary>
    private Definition? TalkOf(Going going) =>
        (going.Party?.Definition is Definition party ? runner.Rules.TryReference(party, "$.talk") : null)
        ?? (going.Slot is RoutineSlot slot && Services.Talks(going.Character) ? runner.Rules.TryReference(going.Routine!.Definition, $"{slot.Path}.talk") : null)
        ?? Services.TalkOf(runner.Rules, going.Character);

    /// <summary>The figure the character or party with this ID, which goes about on its own, is drawn with now, or null when nothing says.</summary>
    public Definition? SpriteOf(string character) =>
        GoingOf(character) is Going going ? SpriteOf(going, BehaviorCapability.Of(going.Character)) : null;

    /// <summary>The figure it is drawn with: one it was given, its state's, its schedule's, else its own look.</summary>
    private Definition? SpriteOf(Going going, CharacterBehavior state)
    {
        if (state.Sprite is string given && runner.Rules.Find(DefinitionTypes.Asset, given, out _) is Definition asset)
        {
            return asset;
        }

        if (going.Party?.Definition is Definition party && runner.Rules.TryReference(party, "$.sprite") is Definition shown)
        {
            return shown;
        }

        if (going.Routine is Routine routine)
        {
            if (runner.Rules.TryReference(routine.Definition, $"$.behavior.state_sprites.{state.State}") is Definition doing)
            {
                return doing;
            }

            if (going.Slot is RoutineSlot slot && runner.Rules.TryReference(routine.Definition, $"{slot.Path}.sprite") is Definition during)
            {
                return during;
            }
        }

        return going.Character.Look?.Sprite;
    }

    /// <summary>
    /// How many distinct actors may share one map cell in <paramref name="area"/>: the
    /// number of slots in its slot layout (<c>cell_slots</c>, else the campaign's), or 1.
    /// </summary>
    public int MaxPerCell(Definition? area = null) =>
        Tactics.SlotLayout.For(runner.Rules, area ?? State.Area, State.Campaign).Slots.Count;

    internal sealed class CellOccupancy((int X, int Y) partyCell, int maxPerCell, HashSet<(int X, int Y)>? blockedCells = null)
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
    /// Snaps everyone with a <c>schedule</c> in <paramref name="area"/> directly to its
    /// currently active slot's anchor cell upon area entry, avoiding any off-screen simulation.
    /// Anyone placed where they are since this part of it began stays, as do those with no schedule.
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
        static bool Stays(ActiveActor actor) =>
            !actor.HasSchedule || (BehaviorCapability.Of(actor.Character) is CharacterBehavior { Held: true } state && state.Slot == actor.Going.Index);
        foreach (ActiveActor actor in actors.Where(actor => Stays(actor) && !actor.Passable))
        {
            taken.Add(actor.X, actor.Y);
        }

        foreach (ActiveActor actor in actors.Where(actor => !Stays(actor)))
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

            Step(actor.Going, tx, ty);
            CharacterBehavior state = BehaviorCapability.For(actor.Character);
            state.Station = (actor.HomeX, actor.HomeY);
            taken.Add(tx, ty);
            if (actor.Movement == "patrol")
            {
                state.Waypoint = 0;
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
    /// Where the character or party with this ID is, for expressions: in <paramref name="areaFilter"/> when it
    /// names an area (<c>""</c> is <paramref name="currentArea"/>), else anywhere. Null when it is not there.
    /// </summary>
    public (string AreaId, int X, int Y)? LocateForExpression(string id, string? areaFilter, Definition? currentArea = null)
    {
        (Definition Area, int X, int Y)? at = null;
        Characters.CharacterParty? party = runner.Parties.Find(id);
        if (party is { Together: true } && !runner.Parties.IsPlayers(party))
        {
            at = party.Position is Characters.CharacterPosition shared ? (shared.Area, shared.X, shared.Y) : null;
        }
        else if ((party?.Leader ?? State.Characters.AllCharacters.Find(id)) is Characters.Character character)
        {
            at = Whereabouts.Of(new CampaignContext(runner, null, []), character) is Whereabouts here && runner.Rules.Find(DefinitionTypes.Area, here.Area, out _) is Definition area
                ? (area, here.CellX, here.CellY)
                : null;
        }

        if (at is not (Definition found, int x, int y))
        {
            return null;
        }

        string wanted = areaFilter is null ? found.QualifiedId : areaFilter.Length == 0 ? (currentArea ?? State.Area).QualifiedId : areaFilter;
        return wanted == found.QualifiedId || wanted == found.Id ? (found.Id, x, y) : null;
    }

    /// <summary>How far <paramref name="who"/> notices what happens, in cells, 0 for not at all: their schedule's word now, else their own.</summary>
    internal int AwarenessOf(Characters.Character who)
    {
        JsonElement radius;
        bool says = GoingOf(who) is Going going
            ? going.Field("awareness_radius", out radius, out _)
            : Own(out radius);
        return says ? Math.Max(0, radius.GetInt32()) : Witnesses.DefaultAwareness;

        bool Own(out JsonElement value)
        {
            value = default;
            return RoutineOf(who) is Routine routine && routine.Behavior.TryGetProperty("awareness_radius", out value);
        }
    }

    /// <summary>
    /// The IDs of those who see something <paramref name="by"/> does at <paramref name="place"/>, or the party for null
    /// (see <see cref="Witnesses.Seeing"/>).
    /// </summary>
    internal List<string> WitnessesOf(string? by, Definition area, WorldPoint place, int radius, bool requireLos = true) =>
        [.. Witnesses.Seeing(new CampaignContext(runner, null, []), by, area, place, radius, requireLos).Select(who => who.Id)];

    /// <summary>Where the party is in the current area.</summary>
    internal WorldPoint PartyPlace()
    {
        Whereabouts party = Whereabouts.OfPartyMember(new CampaignContext(runner, null, []), -1);
        return new WorldPoint(party.Area, party.X, party.Y, party.Z);
    }

    /// <summary>Whether the character with this ID goes about in <paramref name="area"/>, by itself or with its party, is aware, and can see the party.</summary>
    public bool IsInSightOfParty(Definition area, string id)
    {
        string going = State.Characters.AllCharacters.Find(id)?.Party is { Together: true } party ? party.Id : id;
        ActiveActor? actor = InArea(area).FirstOrDefault(a => a.Id == going);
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
        string? subject = json.TryGetProperty("subject", out JsonElement actorEl) && actorEl.ValueKind == JsonValueKind.String ? actorEl.GetString() : null;
        string? by = json.TryGetProperty("by", out JsonElement byEl) ? byEl.GetString() : null;
        int radius = json.TryGetProperty("radius", out JsonElement radEl) ? Math.Max(0, radEl.GetInt32()) : 8;
        bool requireLos = !json.TryGetProperty("los", out JsonElement losEl) || losEl.GetBoolean();
        (int x, int y) = (State.X, State.Y);
        WorldPoint place = PartyPlace();
        if (json.TryGetProperty("at", out JsonElement atEl))
        {
            (x, y) = (atEl[0].GetInt32(), atEl[1].GetInt32());
            place = Witnesses.PointOf(runner, State.Area, x, y);
        }

        string? witnessState = json.TryGetProperty("witness_state", out JsonElement wsEl) && wsEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(wsEl.GetString())
            ? wsEl.GetString()
            : null;

        List<string> witnesses = WitnessesOf(by, State.Area, place, radius, requireLos);
        facts.Add(new FaultFact(faultKind, State.Area.QualifiedId, x, y, owner, by, subject, witnesses));

        if (witnesses.Count > 0)
        {
            Places.Faults.Add(new FaultRecord(faultKind, State.Area.QualifiedId, x, y, owner, by, subject, witnesses));
            if (witnessState is not null)
            {
                foreach (string witness in witnesses)
                {
                    IncrementMemory(witness, witnessState);
                }

                if (AreaObjects.IsOwnedByOther(owner))
                {
                    IncrementMemory(owner, witnessState);
                }
            }

            foreach (string witness in witnesses)
            {
                if (State.Characters.AllCharacters.Find(witness) is Characters.Character who
                    && RoutineOf(who) is Routine routine
                    && runner.Rules.TryReference(routine.Definition, "$.behavior.on_witness") is Definition onWitness)
                {
                    runner.Chain.Run(onWitness, dice, facts);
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

    /// <summary>
    /// What a character (by ID, or as an owner is written, <c>character:&lt;id&gt;</c>) or a <c>faction:&lt;id&gt;</c>
    /// remembers under <paramref name="key"/>, or null.
    /// </summary>
    internal Kernel.Expressions.Value? Memory(string who, string key) =>
        MemoryOf(who, write: false) is IDictionary<string, Kernel.Expressions.Value> memory && memory.TryGetValue(key, out Kernel.Expressions.Value value) ? value : null;

    private IDictionary<string, Kernel.Expressions.Value>? MemoryOf(string who, bool write)
    {
        string id = who.StartsWith("character:", StringComparison.Ordinal) ? who["character:".Length..] : who;
        if (State.Characters.AllCharacters.Find(id) is Characters.Character character)
        {
            return (write ? BehaviorCapability.For(character) : BehaviorCapability.Of(character)).Memory;
        }

        return who.StartsWith("faction:", StringComparison.Ordinal) ? Places.MemoryOf(who) : null;
    }

    private void IncrementMemory(string who, string key)
    {
        if (MemoryOf(who, write: true) is IDictionary<string, Kernel.Expressions.Value> memory)
        {
            decimal current = memory.TryGetValue(key, out Kernel.Expressions.Value value) && value.Type == Kernel.Expressions.ExprType.Number ? value.Number : 0m;
            memory[key] = Kernel.Expressions.Value.Of(current + 1m);
        }
    }

    /// <summary>Runs a <c>set_memory</c> event: a character or faction remembers one thing.</summary>
    internal Definition? RunSetMemory(Definition evt, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        string who = json.GetProperty("who").GetString()!;
        if (MemoryOf(who, write: true) is not IDictionary<string, Kernel.Expressions.Value> memory)
        {
            facts.Add(new RefusedFact($"No character has the ID '{who}'. A faction is \"faction:<id>\"."));
            return runner.Chain.Next(evt, "$.next");
        }

        Evaluator evaluator = new(runner.Rules, null);
        memory[json.GetProperty("key").GetString()!] = CampaignRunner.Located(evt, "$.value", () =>
            evaluator.Evaluate(runner.Rules.Expression(evt, "$.value"), runner.Operations.Scope()));
        return runner.Chain.Next(evt, "$.next");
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

    private CellOccupancy BuildOccupancy(Definition area, IReadOnlyList<ActiveActor> actors)
    {
        (int px, int py) = area == State.Area ? (State.X, State.Y) : (-1, -1);
        CellOccupancy occupied = new((px, py), MaxPerCell(area), runner.Board.BlockingCells(area));
        foreach (ActiveActor actor in actors.Where(actor => !actor.Passable))
        {
            occupied.Add(actor.X, actor.Y);
        }

        return occupied;
    }

    /// <summary>
    /// Moves everyone in the current area by up to one step each (schedules, wandering, patrols, chasing the party and
    /// <c>character.turn</c> handlers), then has one of those now beside the party who start talking by themselves do so.
    /// Returns <see langword="true"/> when that happened.
    /// </summary>
    internal bool Step(DiceRoller dice, List<PlayFact> facts)
    {
        Definition startArea = State.Area;
        IReadOnlyList<ActiveActor> actors = InArea(startArea);
        if (actors.Count == 0)
        {
            return false;
        }

        AreaMap map = runner.Grid.Map(startArea);
        runner.Rules.AreaTilemaps.TryGetValue(startArea, out ResolvedTilemap? tilemap);
        AreaGrid grid = new(runner, startArea);
        CellOccupancy occupied = BuildOccupancy(startArea, actors);
        bool heard = runner.Rules.Domains.HasEventListeners(RpgHooks.CharacterTurn, runner.Rules.Scripts);
        bool followed = runner.Rules.Domains.HasEventListeners(MovementHooks.Committed, runner.Rules.Scripts);
        foreach (string id in actors.Select(actor => actor.Id))
        {
            // Whoever acted before may have sent this one away or moved it.
            if (Find(id) is not ActiveActor actor || actor.Going.At.Area != startArea)
            {
                continue;
            }

            if (actor.Down)
            {
                continue;
            }

            if (actor.ActsEveryTurns > 1)
            {
                CharacterBehavior waiting = BehaviorCapability.For(actor.Character);
                if (actor.TurnsUntilAct > 1)
                {
                    waiting.TurnsUntilAct = actor.TurnsUntilAct - 1;
                    continue;
                }

                waiting.TurnsUntilAct = actor.ActsEveryTurns;
            }

            Settle(actor);
            if (heard)
            {
                runner.RaiseCharacterTurn(actor, dice, facts);
                if (State.Ended || runner.IsAwaitingInput() || State.Area != startArea)
                {
                    return false;
                }

                occupied = BuildOccupancy(startArea, InArea(startArea));
                if (Find(id) is not ActiveActor after || after.Going.At.Area != startArea || (after.X, after.Y) != (actor.X, actor.Y))
                {
                    continue;
                }

                actor = after;
            }

            if (NextStep(actor, map, tilemap, grid, occupied, dice) is not (int targetX, int targetY) || (targetX, targetY) == (actor.X, actor.Y) || occupied.IsBlocked(targetX, targetY))
            {
                continue;
            }

            Step(actor.Going, targetX, targetY);
            if (actor.HasSchedule && (targetX, targetY) == (actor.HomeX, actor.HomeY))
            {
                BehaviorCapability.For(actor.Character).Station = (actor.HomeX, actor.HomeY);
            }

            int told = facts.Count;
            Moved(actor, startArea, [(targetX, targetY)], 1.0, dice, facts);
            if (State.Ended || runner.IsAwaitingInput() || State.Area != startArea)
            {
                return false;
            }

            if (followed || facts.Count > told)
            {
                // What a step sets off may have sent others away or moved them (#12016).
                occupied = BuildOccupancy(startArea, InArea(startArea));
            }
            else
            {
                occupied.Move((actor.X, actor.Y), (targetX, targetY));
            }
        }

        if (State.Ended || runner.IsAwaitingInput() || State.Area != startArea)
        {
            return false;
        }

        bool met = Meet(dice, facts, null);
        runner.Puzzles.SyncWeightedTriggers(State.Area, dice, facts);
        return met;
    }

    /// <summary>
    /// The first of those beside the party who start talking by themselves (or <paramref name="only"/>) does so, whether
    /// or not anyone did. <paramref name="beside"/> says the one named is known to be beside it, where that isn't a matter of cells.
    /// </summary>
    internal bool Meet(DiceRoller dice, List<PlayFact> facts, string? only, bool beside = false)
    {
        if (State.Ended || runner.IsAwaitingInput())
        {
            return false;
        }

        if (beside)
        {
            return Find(only!) is { OnContact: true, Event: not null } close && Engage(close, dice, facts);
        }

        AreaGrid grid = new(runner, State.Area);
        foreach ((ActiveActor nearby, Facing dir) in Adjacent().Where(entry => only is null || entry.Actor.Id == only))
        {
            if (nearby.OnContact && (nearby.Event is not null || nearby.IsHostile) && grid.CanCross(nearby.X, nearby.Y, Facings.Turn(dir, 2)))
            {
                return Engage(nearby, dice, facts);
            }
        }

        return false;
    }

    /// <summary>Someone standing where this part of their schedule is spent has settled there.</summary>
    private void Settle(ActiveActor actor)
    {
        if (actor.Going.After is not null && actor.Character.Position?.Area != actor.Going.At.Area)
        {
            // They came here with whom they follow, and walk from here on.
            Step(actor.Going, actor.Going.At);
        }

        if (actor.HasSchedule && (actor.X, actor.Y) == (actor.HomeX, actor.HomeY))
        {
            BehaviorCapability.For(actor.Character).Station = (actor.HomeX, actor.HomeY);
        }
    }

    /// <summary>The cell <paramref name="actor"/> steps to next as its day has it, or null to stay.</summary>
    private (int X, int Y)? NextStep(ActiveActor actor, AreaMap map, ResolvedTilemap? tilemap, AreaGrid grid, CellOccupancy occupied, DiceRoller dice) => actor.Movement switch
    {
        "still" when actor.HasSchedule && (actor.X, actor.Y) != (actor.HomeX, actor.HomeY) =>
            StepToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied),
        "wander" => StepWandering(actor, map, tilemap, grid, occupied, dice),
        "patrol" => StepPatrolling(actor, grid, occupied),
        "chase" => StepChasing(actor, map, grid, occupied),
        "follow" => StepAfter(actor, map, grid, occupied),
        _ => null,
    };

    /// <summary>The cells of the current area that are taken, for someone in a tactics body to walk around: the <paramref name="bodies"/>' own, and those of people without one.</summary>
    internal CellOccupancy Occupied(IEnumerable<(int X, int Y)> bodies)
    {
        CellOccupancy occupied = BuildOccupancy(State.Area, [.. InArea().Where(actor => !actor.HasBody)]);
        foreach ((int x, int y) in bodies)
        {
            occupied.Add(x, y);
        }

        return occupied;
    }

    /// <summary>The cell the character or party with this ID, in a tactics body on a grid, steps to next as their day has it, or null to stay.</summary>
    internal (int X, int Y)? NextStep(string who, CellOccupancy occupied, DiceRoller dice)
    {
        if (Find(who) is not ActiveActor actor)
        {
            return null;
        }

        Settle(actor);
        Definition area = actor.Going.At.Area;
        runner.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        (int X, int Y)? next = NextStep(actor, runner.Grid.Map(area), tilemap, new AreaGrid(runner, area), occupied, dice);
        return next == (actor.X, actor.Y) ? null : next;
    }

    /// <summary>What someone in a continuous area is about: wandering within <paramref name="Radius"/> of their place, or walking to a cell, after the party or after the one who stands at <paramref name="After"/>.</summary>
    internal readonly record struct Errand(bool Wanders, int? Radius, (int X, int Y)? Goal, bool AfterParty, WorldPoint? After = null);

    /// <summary>What the character or party with this ID does next in a continuous area as their day has it. <paramref name="at"/> says whether they have reached a cell.</summary>
    internal Errand ErrandOf(string id, Func<(int X, int Y), bool> at)
    {
        if (Find(id) is not ActiveActor actor)
        {
            return default;
        }

        Characters.Character who = actor.Character;

        (int X, int Y) home = (actor.HomeX, actor.HomeY);
        bool settled = !actor.HasSchedule || BehaviorCapability.Of(who).Station == home;
        if (!settled && at(home))
        {
            BehaviorCapability.For(who).Station = home;
            settled = true;
        }

        switch (actor.Movement)
        {
            case "wander" when settled:
                return new Errand(true, actor.Radius, null, false);
            case "patrol" when actor.Waypoints is { Count: > 0 } waypoints:
                CharacterBehavior state = BehaviorCapability.For(who);
                if (at(waypoints[state.Waypoint % waypoints.Count]))
                {
                    state.Waypoint = (state.Waypoint + 1) % waypoints.Count;
                }

                return new Errand(false, null, waypoints[state.Waypoint % waypoints.Count], false);
            case "chase" when ChasesNow(actor):
                return new Errand(false, null, (State.X, State.Y), true);
            case "follow" when actor.Going is { After: not null, Anchor: Characters.CharacterPosition there }:
                Settle(actor);
                Whereabouts place = Whereabouts.Of(runner, there);
                return new Errand(false, null, home, false, new WorldPoint(place.Area, place.X, place.Y, place.Z));
            default:
                return new Errand(false, null, actor.HasSchedule && !at(home) ? home : null, false);
        }
    }

    private bool ChasesNow(ActiveActor actor) =>
        (actor.ChaseRange is not int range || Distance(actor.X, actor.Y, State.X, State.Y) <= range)
        && (!actor.ChaseSight || runner.World.InSight(PlaceOf(actor), PartyPlace()));

    private WorldPoint PlaceOf(ActiveActor actor)
    {
        (double x, double y, double z) = PoseOf(actor);
        return new WorldPoint(State.Area.QualifiedId, x, y, z);
    }

    private (int X, int Y)? StepWandering(ActiveActor actor, AreaMap map, ResolvedTilemap? tilemap, AreaGrid grid, CellOccupancy occupied, DiceRoller dice)
    {
        if (actor.HasSchedule && BehaviorCapability.For(actor.Character) is CharacterBehavior state && state.Station != (actor.HomeX, actor.HomeY))
        {
            // It walks to where this part of its schedule is spent before it wanders there.
            state.Station = null;
            return StepToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied);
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

        CharacterBehavior state = BehaviorCapability.For(actor.Character);
        int wpIndex = state.Waypoint % waypoints.Count;
        if ((actor.X, actor.Y) == waypoints[wpIndex])
        {
            wpIndex = (wpIndex + 1) % waypoints.Count;
            state.Waypoint = wpIndex;
        }

        (int X, int Y) goal = waypoints[wpIndex];
        (int X, int Y)? next = StepToward(grid, (actor.X, actor.Y), [goal], occupied);
        if (next == goal)
        {
            state.Waypoint = (wpIndex + 1) % waypoints.Count;
        }

        return next;
    }

    private (int X, int Y)? StepChasing(ActiveActor actor, AreaMap map, AreaGrid grid, CellOccupancy occupied)
    {
        if (CanContact(map, grid, actor.X, actor.Y, State.X, State.Y))
        {
            return null;
        }

        bool inRange = actor.ChaseRange is null || Distance(actor.X, actor.Y, State.X, State.Y) <= actor.ChaseRange.Value;
        bool hasSight = !actor.ChaseSight
            || runner.World.InSight(GridWorld.Point(State.Area, actor.X, actor.Y), GridWorld.Point(State.Area, State.X, State.Y));
        if (inRange && hasSight)
        {
            return StepBeside(actor, map, grid, occupied, State.X, State.Y);
        }

        if (actor.HasSchedule && (actor.X, actor.Y) != (actor.HomeX, actor.HomeY))
        {
            return StepToward(grid, (actor.X, actor.Y), [(actor.HomeX, actor.HomeY)], occupied);
        }

        return null;
    }

    /// <summary>The cell <paramref name="actor"/> steps to next on its way to a free one beside (<paramref name="x"/>, <paramref name="y"/>), or null when there is none.</summary>
    private static (int X, int Y)? StepBeside(ActiveActor actor, AreaMap map, AreaGrid grid, CellOccupancy occupied, int x, int y)
    {
        List<(int X, int Y)> beside = [];
        foreach (Facing dir in Enum.GetValues<Facing>())
        {
            (int ax, int ay) = map.StepFrom(x, y, dir);
            if (map.Contains(ax, ay) && !occupied.IsBlocked(ax, ay) && grid.CanCross(ax, ay, Facings.Turn(dir, 2)))
            {
                beside.Add((ax, ay));
            }
        }

        return beside.Count > 0 ? StepToward(grid, (actor.X, actor.Y), beside, occupied) : null;
    }

    private static bool CanContact(AreaMap map, AreaGrid grid, int actorX, int actorY, int x, int y)
    {
        foreach (Facing dir in Enum.GetValues<Facing>())
        {
            (int nx, int ny) = map.StepFrom(actorX, actorY, dir);
            if (nx == x && ny == y && grid.CanCross(actorX, actorY, dir))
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

        if (InArea().Any(actor => AreaObjects.MatchesActorName(trimmed, actor.ShortName, actor.Name)))
        {
            return true;
        }

        return FindPartyTalkTarget(trimmed) is not null;
    }

    private Characters.Character? FindPartyTalkTarget(string trimmed) =>
        State.Party.FirstOrDefault(member =>
            AreaObjects.MatchesActorName(trimmed, member.Template?.Id ?? member.Id, member.Name)
            || (!string.IsNullOrEmpty(member.Id) && AreaObjects.MatchesActorName(trimmed, member.Id, member.Name)));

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

        if (InArea().FirstOrDefault(actor => AreaObjects.MatchesActorName(trimmed, actor.ShortName, actor.Name)) is ActiveActor distant)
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

        if (FindPartyTalkTarget(trimmed) is Characters.Character companion)
        {
            if (companion.HasVitals && Combat.DefeatedRule.Holds(runner.Rules, companion))
            {
                facts.Add(new RefusedFact($"{companion.Name} cannot speak right now."));
                return;
            }

            if (Services.TalkOf(runner.Rules, companion) is Definition talkEvent)
            {
                runner.Asking.SetActiveSpeaker(
                    companion.Id,
                    companion.Name,
                    companion.Id,
                    companion.Faction ?? Characters.Attitudes.PartyFaction,
                    companion.Party?.Id,
                    State.Area,
                    State.ElapsedSteps);
                runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(talkEvent, dice, facts));
                runner.PartyStatus.EnsureEmptyPartyWipeFallback(State.Area, dice, facts);
                return;
            }

            if (runner.AreaObjects.TryExecuteVerbNoun($"talk {trimmed}", dice, facts, reportNearMiss: true))
            {
                return;
            }

            facts.Add(new RefusedFact($"{companion.Name} has nothing to say."));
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
        if (!Engage(actor, dice, facts))
        {
            facts.Add(new RefusedFact($"{actor.Name} has nothing to say."));
        }
    }

    /// <summary>
    /// Uses a service of someone within two cells: <c>[name] [service]</c>. When those words fit several, or none are
    /// given, it says what there is.
    /// </summary>
    internal void UseService(string? asked, DiceRoller dice, List<PlayFact> facts)
    {
        List<(ActiveActor Actor, Service Service)> offered =
        [
            .. InArea()
                .Where(actor => !actor.Down && Math.Max(Math.Abs(actor.X - State.X), Math.Abs(actor.Y - State.Y)) <= 2)
                .SelectMany(EachOf)
                .SelectMany(actor => Services.OffersOf(runner.Rules, actor.Character)
                    .Where(service => service.On)
                    .Select(service => (actor, service))),
        ];
        if (offered.Count == 0)
        {
            facts.Add(new RefusedFact("nobody nearby offers a service."));
            return;
        }

        string words = AreaObjects.StripLeadingArticles((asked ?? "").Trim());
        List<(ActiveActor Actor, Service Service)> fitting = [.. offered.Where(entry => Fits(words, entry.Actor, entry.Service))];
        if (words.Length > 0 && fitting.Count == 1)
        {
            (ActiveActor actor, Service service) = fitting[0];
            State.Facing = actor.X == State.X && actor.Y == State.Y ? State.Facing : AreaObjects.DirectionFromTo(State.X, State.Y, actor.X, actor.Y);
            Engage(actor with { Event = service.Event }, dice, facts);
            return;
        }

        string list = string.Join("; ", (fitting.Count > 0 ? fitting : offered)
            .GroupBy(entry => entry.Actor.Character)
            .Select(group => $"{group.First().Actor.Name} offers {string.Join(", ", group.Select(entry => entry.Service.Name))}"));
        facts.Add(words.Length == 0
            ? new TextFact($"{list}. Use one with `service <name> <service>`.")
            : new RefusedFact(fitting.Count == 0 ? $"nobody nearby offers '{words}': {list}." : $"which one? {list}. Use `service <name> <service>`."));

        // Each member of a party offers their own.
        IEnumerable<ActiveActor> EachOf(ActiveActor actor) => actor.Party is null ? [actor]
            : actor.Party.Members.Where(member => !(member.HasVitals && Combat.DefeatedRule.Holds(runner.Rules, member))).Select(member => actor with { Character = member, Name = member.Name });

        static bool Fits(string words, ActiveActor actor, Service service)
        {
            if (Named(words, service) || AreaObjects.MatchesActorName(words, actor.ShortName, actor.Name))
            {
                return true;
            }

            for (int space = words.IndexOf(' ', StringComparison.Ordinal); space > 0; space = words.IndexOf(' ', space + 1))
            {
                if (AreaObjects.MatchesActorName(words[..space], actor.ShortName, actor.Name) && Named(words[(space + 1)..], service))
                {
                    return true;
                }
            }

            return false;
        }

        static bool Named(string words, Service service) =>
            words.Equals(service.Id, StringComparison.OrdinalIgnoreCase) || words.Equals(service.Name, StringComparison.OrdinalIgnoreCase);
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

    /// <summary>Tells everything that follows movement that <paramref name="actor"/> went from its cell through <paramref name="cells"/>.</summary>
    private void Moved(ActiveActor actor, Definition area, IReadOnlyList<(int X, int Y)> cells, double distance, DiceRoller dice, List<PlayFact> facts) =>
        GridExploration.CommitMoverMovement(
            runner,
            actor.Mover,
            area,
            new WorldPoint(area.QualifiedId, actor.X, actor.Y, 0.0),
            new WorldPoint(area.QualifiedId, cells[^1].X, cells[^1].Y, 0.0),
            cells,
            distance,
            continuous: false,
            dice,
            facts);

    /// <summary>The name of what the character is doing, or "" when no character has the ID.</summary>
    public string BehaviorStateOf(string id) =>
        State.Characters.AllCharacters.Find(id) is Characters.Character character ? BehaviorCapability.Of(character).State : "";

    /// <summary>
    /// Moves a character standing by itself, or a party that travels together, to a cell of the area it is in, or some steps in a direction. When
    /// <paramref name="checkCollision"/> is true, walls, tiles, the party, other people and blocking objects stop it.
    /// Returns what stopped it, or null.
    /// </summary>
    internal string? MoveCharacter(
        string id,
        (int X, int Y)? explicitAt,
        string? direction,
        int steps,
        bool checkCollision,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (Find(id) is not ActiveActor actor)
        {
            return State.Characters.AllCharacters.Find(id) is Characters.Character character
                ? $"{character.Name} isn't standing on a map alone; whoever is in a party or a tactics body moves with it."
                : $"no character or party on a map has the ID '{id}'.";
        }

        Definition area = actor.Going.At.Area;
        int startX = actor.X;
        int startY = actor.Y;
        AreaMap map = runner.Grid.Map(area);
        AreaGrid grid = new(runner, area);
        runner.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        CellOccupancy occupied = BuildOccupancy(area, InArea(area));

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
                return $"cell [{tx}, {ty}] is blocked for {actor.Name}.";
            }

            Step(actor.Going, tx, ty);
            if ((tx, ty) != (startX, startY))
            {
                Moved(actor, area, [(tx, ty)], Distance(startX, startY, tx, ty), dice, facts);
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(direction))
        {
            return "move_character needs at or direction.";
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

                if (CanContact(map, grid, cx, cy, State.X, State.Y))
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
                return $"'{direction}' is not a direction.";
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
            return $"{actor.Name} could not move {direction}.";
        }

        Step(actor.Going, cx, cy);
        Moved(actor, area, crossedCells, crossedCells.Count, dice, facts);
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

    /// <summary>Changes what a character is doing, the figure it is drawn with, whether others walk through it, or how often it acts. Returns what is wrong, or null.</summary>
    internal string? SetBehavior(string id, string? doing, string? sprite, bool? passable, int? actsEveryTurns, string? follow, List<PlayFact> facts)
    {
        if (State.Characters.AllCharacters.Find(id) is not Characters.Character character)
        {
            return $"no character has the ID '{id}'.";
        }

        if (doing is not null && string.IsNullOrWhiteSpace(doing))
        {
            return "a state needs a name.";
        }

        if (actsEveryTurns < 1)
        {
            return "acts_every_turns must be at least 1.";
        }

        if (follow is { Length: > 0 } && (follow == id || State.Characters.AllCharacters.Find(follow) is null))
        {
            return follow == id ? "nobody follows themselves." : $"no character has the ID '{follow}'.";
        }

        string? drawn = null;
        if (!string.IsNullOrWhiteSpace(sprite))
        {
            if (runner.Rules.Find(DefinitionTypes.Asset, sprite, out string? problem) is not Definition asset)
            {
                return problem;
            }

            drawn = asset.QualifiedId;
        }

        CharacterBehavior state = BehaviorCapability.For(character);
        state.State = doing ?? state.State;
        state.Sprite = sprite is null ? state.Sprite : drawn;
        state.Passable = passable ?? state.Passable;
        if (follow is not null)
        {
            state.Follows = follow;
            FollowersChanged();
        }

        if (actsEveryTurns is int cadence)
        {
            (state.ActsEveryTurns, state.TurnsUntilAct) = (cadence, cadence);
        }

        facts.Add(new BehaviorChangedFact(character.Id, character.Name, state.State, state.Sprite, state.ActsEveryTurns));
        return null;
    }
}
