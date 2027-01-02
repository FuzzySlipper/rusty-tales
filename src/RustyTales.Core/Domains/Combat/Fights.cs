using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The campaign's turn fights (<see cref="CombatDomain"/>): starting one from
/// an event, an encounter or a rest ambush, the waiting fight's typed
/// commands, restoring a saved one and finishing it. The fight itself is
/// <see cref="CombatRunner"/>'s. It runs on the campaign's clock, which moves
/// only as each turn's result plays out; the party fights as the characters
/// themselves, so what the world does to them meanwhile reaches the fight.
/// </summary>
public sealed class Fights(CampaignRunner runner) : IFightWorld
{
    private CombatRunner? _combat;
    private DiceRoller? _combatDice;

    /// <summary>Where what the world does while a turn plays out is reported: the facts of the command being run.</summary>
    private List<PlayFact> _facts = [];

    /// <summary>Whether a turn's result is playing out now, so that the clock moves although a fight is waiting.</summary>
    internal bool Playing { get; private set; }

    /// <summary>
    /// Whether the fight stopped with time still to play: it began while the clock was already
    /// moving, or what came due as it played failed. <see cref="ResumeCombat"/> takes it on.
    /// </summary>
    public bool WaitsForClock => !_running && StoppedShort;

    /// <summary>Whether a command or an event is working through the fight now.</summary>
    private bool _running;

    private bool StoppedShort => State.PendingCombat is { Finalized: false } pending
        && (_combat?.Phase ?? pending.Continuation.Phase) is CombatPhase.Advancing or CombatPhase.NotStarted;

    /// <summary>The live combat runner while a campaign fight is active, or null outside combat.</summary>
    internal CombatRunner? ActiveCombatRunner => _combat;

    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>The current live combat view, or null while campaign events run.</summary>
    public CombatObservation? Current => _combat?.Observe();

    /// <summary>Loads a saved live combat when needed and observes it without advancing or drawing.</summary>
    public CombatObservation? ObserveCombat(ITalesRandom random)
    {
        if (State.PendingCombat is null)
        {
            return null;
        }

        return InCombat(random, [], () => _combat!.Observe());
    }

    /// <summary>Submits one typed combat command through the campaign owner.</summary>
    public CampaignCombatCommandResult SubmitCombat(CombatCommand command, ITalesRandom random)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (Refused(random) is CampaignCombatCommandResult refused)
        {
            return refused;
        }

        List<PlayFact> facts = [];
        return RunCommand(random, facts, () =>
        {
            if (StoppedShort)
            {
                return StoppedForClock();
            }

            CombatCommandResult result = _combat!.Submit(command);
            return Committed(result.Accepted, result.Reason, result.Observation, facts);
        });
    }

    /// <summary>Changes one combatant's controller without changing its turn or resources.</summary>
    public CampaignCombatCommandResult SetCombatController(string actorId, CombatControlMode mode, ITalesRandom random)
    {
        if (Refused(random) is CampaignCombatCommandResult refused)
        {
            return refused;
        }

        List<PlayFact> facts = [];
        return RunCommand(random, facts, () =>
        {
            if (!_combat!.SetController(actorId, mode))
            {
                return new CampaignCombatCommandResult(false, $"Unknown combatant '{actorId}'.", _combat.Observe(), []);
            }

            if (State.Party.FirstOrDefault(member => member.Id == actorId) is Character character)
            {
                character.CombatControlPreference = mode;
            }

            return Committed(true, null, _combat.Observe(), facts);
        });
    }

    /// <summary>Temporarily resolves one manual actor's current turn automatically.</summary>
    public CampaignCombatCommandResult StepCombatAutomatically(string actorId, ITalesRandom random)
    {
        if (Refused(random) is CampaignCombatCommandResult refused)
        {
            return refused;
        }

        List<PlayFact> facts = [];
        return RunCommand(random, facts, () =>
        {
            if (StoppedShort)
            {
                return StoppedForClock();
            }

            CombatCommandResult result = _combat!.StepAutomaticTurn(actorId);
            return Committed(result.Accepted, result.Reason, result.Observation, facts);
        });
    }

    /// <summary>
    /// Takes a fight that stopped with time still to play (<see cref="WaitsForClock"/>) on to its next
    /// choice or its end. The turn that owes the time has happened and isn't taken again.
    /// </summary>
    public CampaignCombatCommandResult ResumeCombat(ITalesRandom random)
    {
        if (Refused(random) is CampaignCombatCommandResult refused)
        {
            return refused;
        }

        List<PlayFact> facts = [];
        return ResumeCombat(random, facts);
    }

    internal CampaignCombatCommandResult ResumeCombat(ITalesRandom random, List<PlayFact> facts) => RunCommand(random, facts, () =>
    {
        if (!StoppedShort)
        {
            return new CampaignCombatCommandResult(false, "The fight is waiting for a choice, not for the clock.", _combat!.Observe(), []);
        }

        return Committed(true, null, _combat!.Advance(), facts);
    });

    private CampaignCombatCommandResult StoppedForClock() => new(
        false,
        "The last turn's time hasn't finished playing out; go on with `combat continue` first.",
        _combat!.Observe(),
        []);

    /// <summary>Why no combat command can run now: there is no fight, a failed wake has stopped time, or it is still passing.</summary>
    private CampaignCombatCommandResult? Refused(ITalesRandom random) =>
        State.PendingCombat is null ? NoCombat()
        : runner.TimeStopped ? new CampaignCombatCommandResult(false, runner.StoppedRefusal(), ObserveCombat(random) ?? NoCombatObservation(), [])
        : runner.StillPassing ? new CampaignCombatCommandResult(false, "Time is still passing; the fight goes on once it has.", ObserveCombat(random) ?? NoCombatObservation(), [])
        : null;

    private CampaignCombatCommandResult NoCombat() => new(false, "No combat is waiting for a command.", NoCombatObservation(), []);

    /// <summary>One command of the fight, then what the party begins once the fight is over and what asked for the player in it.</summary>
    private CampaignCombatCommandResult RunCommand(ITalesRandom random, List<PlayFact> facts, Func<CampaignCombatCommandResult> step)
    {
        CampaignCombatCommandResult? result = null;
        runner.AnsweringFight(random, facts, () => result = InCombat(random, facts, step));
        return result!.Accepted ? result with { Observation = _combat?.Observe() ?? result.Observation } : result;
    }

    /// <summary>
    /// Runs one step against the live fight, loading it from the save first
    /// when needed. A step that fails partway reloads the fight from its last
    /// committed continuation before the failure is reported.
    /// </summary>
    private T InCombat<T>(ITalesRandom random, List<PlayFact> facts, Func<T> step)
    {
        EnsureCombat(random);
        List<PlayFact> outerFacts = _facts;
        bool wasRunning = _running;
        if (!wasRunning)
        {
            RememberFighters();
        }

        _facts = facts;
        _running = true;
        try
        {
            T result = step();
            Domains.Tactics.PartyFormation.Settle(Rules, State);
            return result;
        }
        catch
        {
            Reload(random);
            throw;
        }
        finally
        {
            _facts = outerFacts;
            _running = wasRunning;
        }
    }

    /// <summary>Puts the fight, and everyone in it, back to its last committed continuation, if it wasn't over yet.</summary>
    private void Reload(ITalesRandom random)
    {
        _combat = null;
        _combatDice = null;
        if (State.PendingCombat is not null)
        {
            TakeBackUncommitted();
            EnsureCombat(random);
        }
    }

    long IFightWorld.NowMs => Systemic.StimulusEngine.CurrentGameMs(runner);

    void IFightWorld.Commit() => SyncPendingCombat(State.PendingCombat!);

    bool IFightWorld.Play(CombatRunner fight)
    {
        if (runner.ClockIsMoving)
        {
            // Something the clock was already doing began this fight; it goes on once that is done.
            return false;
        }

        foreach (Combatant member in fight.Sides.SelectMany(side => side.Members))
        {
            Systemic.SystemicDomain.SyncClockIndex(State, member.Character);
        }

        Playing = true;
        try
        {
            runner.PlayFightTime(fight.OwedMs ?? 0, _combatDice!.Random, _facts, left => fight.OwedMs = left, fight.OrdersLandNext);
        }
        catch
        {
            // The turn stands and so does the time that did pass; only the rest is still owed.
            fight.RefreshFighters();
            SyncPendingCombat(State.PendingCombat!);
            throw;
        }
        finally
        {
            Playing = false;
        }

        // A timer may have changed a fighter's scores or gear.
        fight.RefreshFighters();
        return !State.Ended && !runner.TimeStopped;
    }

    void IFightWorld.Stow(ItemCopy item, Character taker)
    {
        runner.ItemMoves.Note(item, "stolen", taker);
        if (State.Party.Contains(taker))
        {
            runner.Packs.Stow(State, item, taker);
        }
        else
        {
            taker.Pack.AddRect(item, runner.Packs.Columns, runner.Packs.Spaces);
        }
    }

    void IFightWorld.Bind(Character arrival, Character by, long lastsMs, string? items) => runner.Temporaries.Bind(arrival, by, lastsMs, items);

    string? IFightWorld.BoundTo(Character fighter) => TemporaryCharacters.Of(fighter)?.BoundTo;

    bool IFightWorld.InParty(Character fighter) => State.Party.Contains(fighter);

    Character IFightWorld.Make(Definition definition, string name, Evaluator fight) => Make(definition, name, null, State.PendingCombat!.Created);

    /// <summary>
    /// Makes a character of the campaign from <paramref name="definition"/> for a fight, adding its ID to
    /// <paramref name="created"/>. Its dice follow from that ID, not from the fight's.
    /// </summary>
    private Character Make(Definition definition, string name, int? level, List<string> created)
    {
        Character made = CharacterMaker.Start(Rules, definition, name, level);
        State.Characters.AllCharacters.AddNumbered(made);
        created.Add(made.Id);
        CharacterMaker.Finish(Rules, made, State);
        return made;
    }

    /// <summary>After an accepted command: saves the fight's continuation and, once it has ended, completes it and runs its outcome chain.</summary>
    private CampaignCombatCommandResult Committed(bool accepted, string? reason, CombatObservation observation, List<PlayFact> facts)
    {
        if (accepted && State.Ended)
        {
            // The adventure ended while a turn played out, so no one is left to finish the fight.
            DropFight();
        }
        else if (accepted)
        {
            SyncPendingCombat(State.PendingCombat!);
            DiceRoller dice = _combatDice!;
            if (_combat!.Phase == CombatPhase.Ended)
            {
                if (CompleteCombat(dice, facts) is Definition next)
                {
                    runner.Chain.Run(next, dice, facts);
                }

                runner.Chain.RunQueued(dice, facts);
            }
        }

        return new CampaignCombatCommandResult(accepted, reason, _combat?.Observe() ?? observation, facts);
    }

    private void DropFight()
    {
        _combat?.RevertPartyTemporaryEffectsOnCombatEnd();
        if (State.PendingCombat is PendingCombatState over)
        {
            List<Character> staying = Staying(over.Created);
            Remove(over.Created.Except(staying.Select(character => character.Id)));
            foreach (Character character in staying)
            {
                runner.Temporaries.StandBeside(character, State.Characters.AllCharacters.Find(TemporaryCharacters.Of(character)!.BoundTo!)!);
            }
        }

        State.PendingCombat = null;
        _committed = null;
        _combat = null;
        _combatDice = null;
    }

    /// <summary>Who <paramref name="character"/> is in the fight now running, or null.</summary>
    internal Combatant? FighterOf(Character character) =>
        _combat?.Sides.SelectMany(side => side.Members).FirstOrDefault(member => ReferenceEquals(member.Character, character));

    /// <summary>Changes a stat of <paramref name="character"/> for good, in a fight or out of one (<see cref="CharacterMutations"/>).</summary>
    internal bool AlterStat(Character character, string stat, decimal? set, decimal by, out decimal delta, out decimal after) =>
        FighterOf(character) is Combatant fighter
            ? _combat!.AlterStat(fighter, stat, set, by, out delta, out after)
            : CharacterMutations.ChangeStat(Rules, character, stat, set, by, out delta, out after);

    /// <summary>Gives levels to <paramref name="character"/> or takes them for good, in a fight or out of one.</summary>
    internal int AlterLevel(Character character, int delta, DiceRoller dice, List<PlayFact> facts, out int level)
    {
        if (FighterOf(character) is Combatant fighter)
        {
            return _combat!.AlterLevel(fighter, delta, out level);
        }

        if (delta <= 0)
        {
            return CharacterMutations.ApplyAlterLevel(Rules, character, delta, out level);
        }

        int given = runner.Advancement.GiveLevels(character, delta, dice, facts);
        level = character.LevelNow;
        return given;
    }

    int IFightWorld.GiveLevels(Character fighter, int count, Evaluator fight) => runner.Advancement.GiveLevels(fighter, count, fight.Dice!, _facts);

    /// <summary>Makes <paramref name="change"/> to <paramref name="character"/> as they are under any shape they have assumed in a fight.</summary>
    internal T InTrueForm<T>(Character character, Func<T> change) =>
        FighterOf(character) is Combatant fighter ? CombatRunner.InTrueForm(fighter, change) : change();

    /// <summary>Tells the fight, if <paramref name="character"/> is in one, that the clock ended <paramref name="condition"/> on them.</summary>
    internal void ConditionEnded(Character character, Definition condition)
    {
        if (FighterOf(character) is Combatant fighter)
        {
            _combat!.RecordConditionEnded(fighter, condition);
        }
    }

    /// <summary>
    /// Those of <paramref name="created"/> who go on after the fight: they are up, have time left, and are bound to
    /// someone who goes on too.
    /// </summary>
    private List<Character> Staying(List<string> created)
    {
        List<Character> staying = [];
        foreach (Character character in created.Select(State.Characters.AllCharacters.Find).OfType<Character>())
        {
            // Whoever calls someone up was there before them.
            if (TemporaryCharacters.Of(character) is { EndsMs: not null, BoundTo: string to }
                && State.Characters.AllCharacters.Find(to) is Character other
                && (!created.Contains(to) || staying.Contains(other))
                && !(character.HasVitals && DefeatedRule.Holds(Rules, character)))
            {
                staying.Add(character);
            }
        }

        return staying;
    }

    /// <summary>
    /// <paramref name="character"/> is leaving the campaign: if they are in the fight, they are out of it, and it keeps
    /// them only to tell what they did. Returns whether they were.
    /// </summary>
    internal bool Depart(Character character)
    {
        if (State.PendingCombat is not PendingCombatState pending || pending.Finalized || FighterOf(character) is not Combatant fighter)
        {
            return false;
        }

        _combat!.Depart(fighter);
        pending.Departed.Add(character);
        return true;
    }

    /// <summary>Takes characters a fight created out of the campaign. It never removes anyone else.</summary>
    private void Remove(IEnumerable<string> created)
    {
        foreach (Character character in created.Select(State.Characters.AllCharacters.Find).OfType<Character>().ToList())
        {
            runner.Temporaries.Remove(character);
        }
    }

    private CombatObservation NoCombatObservation() => new(
        CombatPhase.NotStarted,
        0,
        null,
        null,
        null,
        null,
        [],
        []);

    /// <summary>The live fight, kept between commands; loaded from the saved continuation after a save load or a failed step.</summary>
    private void EnsureCombat(ITalesRandom random)
    {
        if (_combat is not null)
        {
            _combatDice!.Use(random);
            return;
        }

        if (State.PendingCombat is not PendingCombatState pending)
        {
            throw new InvalidOperationException("No campaign combat is pending.");
        }

        string scope = pending.Continuation.RandomScope
            ?? throw new InvalidOperationException("A campaign combat continuation has no random scope.");
        _combatDice = new DiceRoller(random, State.Seed, scope, pending.Continuation.NextRandomKey);
        (List<CombatSide> sides, _) = RestoreSides(pending);
        ProjectedBattlefield? projected = ProjectedBattlefieldFor(pending);
        _combat = CombatRunner.Restore(Rules, pending.Combat, sides, _combatDice, pending.Continuation, pending.Encounter, Setup(pending.Event, pending.Options, allowDisengage: pending.AreaOrigin?.InPlace == true), projected);
        _combat.CollectBehaviorTraces = runner.CollectCombatBehaviorTraces;
        _combat.Domains = State.Domains;
        _combat.HookContext = hookFacts => new CampaignContext(runner, _combatDice, hookFacts);
        _combat.World = this;
    }

    /// <summary>
    /// Computes the deterministic area-projected battlefield for <paramref name="pending"/> when
    /// the fight opted into <c>"layout": "from_area"</c> or <c>"in_place"</c>, or null for standard encounter layouts.
    /// </summary>
    public ProjectedBattlefield? ProjectedBattlefieldFor(PendingCombatState pending)
    {
        if (pending.AreaOrigin is not CombatAreaOrigin origin)
        {
            return null;
        }

        if (!pending.Combat.Json.TryGetProperty("field", out JsonElement fieldEl))
        {
            return null;
        }

        Definition? area = Rules.Find(DefinitionTypes.Area, origin.AreaId, out _);
        if (area is null)
        {
            return null;
        }

        int width = fieldEl.GetProperty("width").GetInt32();
        int height = fieldEl.GetProperty("height").GetInt32();
        if (origin.InPlace)
        {
            return AreaCombatProjector.ProjectInPlace(
                runner,
                area,
                LiveMap(area),
                origin.X,
                origin.Y,
                width,
                height,
                origin.WorldOriginX,
                origin.WorldOriginY);
        }

        return AreaCombatProjector.Project(Rules, area, StructuralMap(area), origin.X, origin.Y, origin.Facing, width, height, State.TileOverridesIn(area));
    }

    /// <summary>Returns an area's live map for in-place combat: opened and broken doors become open passages.</summary>
    private AreaMap LiveMap(Definition area)
    {
        AreaMap map = runner.Grid.Map(area);
        return map.WithEdges((x, y, facing, edge) =>
        {
            string key = State.EdgeKey(area, new AreaEdge(x, y, facing));
            bool opened = State.OpenedDoors.Contains(key) || State.Features.BrokenDoors.Contains(key);
            if (edge == Edge.Door && opened)
            {
                return Edge.Open;
            }

            if (edge == Edge.Secret && State.FoundSecrets.Contains(key))
            {
                return opened ? Edge.Open : Edge.Door;
            }

            if (edge == Edge.Illusory && State.FoundIllusions.Contains(key))
            {
                return Edge.Open;
            }

            return edge;
        });
    }

    /// <summary>Returns an area's structural map: discovered secrets become doorways while opened doors remain doorways.</summary>
    private AreaMap StructuralMap(Definition area)
    {
        AreaMap map = runner.Grid.Map(area);
        return map.WithEdges((x, y, facing, edge) =>
        {
            if (edge == Edge.Secret && State.FoundSecrets.Contains(State.EdgeKey(area, new AreaEdge(x, y, facing))))
            {
                return Edge.Door;
            }

            if (edge == Edge.Illusory && State.FoundIllusions.Contains(State.EdgeKey(area, new AreaEdge(x, y, facing))))
            {
                return Edge.Open;
            }

            return edge;
        });
    }

    private (List<CombatSide> Sides, List<Combatant> Members) RestoreSides(PendingCombatState pending)
    {
        Pack? sharedPack = runner.Packs.Shared ? State.Inventory : null;
        List<Combatant> party = [];
        List<Combatant> enemies = [];
        foreach (PendingCombatantSource source in pending.Participants)
        {
            Character character = State.Characters.AllCharacters.Find(source.Id) ?? pending.Departed.Find(gone => gone.Id == source.Id)
                ?? throw new RuleFailure(new ModuleDiagnostic("save.combat", $"Combatant '{source.Id}' is not a character in this campaign.", pending.Encounter.Module, pending.Encounter.File, "$.participants"));
            Combatant member = Combatant.FromCharacter(Rules, character, State.Party.Contains(character) ? sharedPack : null);
            if (member.Name != source.Name)
            {
                member.Rename(source.Name);
            }

            member.Side = source.Side;
            (source.Side == 0 ? party : enemies).Add(member);
        }

        return ([new CombatSide("Party", party), new CombatSide(pending.Encounter.Name, enemies)], [.. party, .. enemies]);
    }

    /// <summary>Who is in a fight and where they start on its track, for presenting it.</summary>
    private List<FightMember> Members(Definition combat, IReadOnlyList<CombatSide> sides)
    {
        Definition track = Rules.Reference(combat, "$.track");
        Evaluator evaluator = new(Rules, null);
        List<FightMember> members = [];
        for (int side = 0; side < sides.Count; side++)
        {
            for (int index = 0; index < sides[side].Members.Count; index++)
            {
                Combatant member = sides[side].Members[index];
                Creature creature = member.Creature;
                decimal start = evaluator.TrackCurrent(creature, track);
                decimal? max = evaluator.KnownTrackMax(creature, track);
                members.Add(new FightMember(member.Name, side, creature.Template, creature.Template is null ? creature.Class : null, start, max, creature.Position, member.Id));
            }
        }

        return members;
    }

    internal Definition? Fight(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        Definition combat = evt.Json.TryGetProperty("combat", out _)
            ? Rules.Reference(evt, "$.combat")
            : Rules.OfType(DefinitionTypes.Combat).Single();
        Definition? encounter = Rules.TryReference(evt, "$.encounter");
        bool isMirror = evt.Json.TryGetProperty("mirror", out JsonElement mirEl) && mirEl.ValueKind == JsonValueKind.True;
        if (!evt.Json.TryGetProperty("against", out JsonElement against))
        {
            if (encounter is null && isMirror)
            {
                return StartFightWith(evt, null, [], combat, dice, facts);
            }

            return StartFight(evt, encounter!, combat, dice, facts);
        }

        if (Opponents(against.EnumerateArray().Select(id => id.GetString()!), out string? problem) is not List<Character> opponents)
        {
            facts.Add(new RefusedFact(problem!));
            return null;
        }

        return StartFightWith(evt, encounter, opponents, combat, dice, facts);
    }

    /// <summary>
    /// The characters <paramref name="ids"/> name who can fight the player's: characters, and everyone in the parties
    /// named, who isn't down. Null, and why, when one of the IDs names nobody or nobody is up.
    /// </summary>
    internal List<Character>? Opponents(IEnumerable<string> ids, out string? problem)
    {
        if (runner.Parties.Named(ids, out problem) is not List<Character> named)
        {
            return null;
        }

        List<Character> found = [.. named.Where(who => !(who.HasVitals && DefeatedRule.Holds(Rules, who)))];

        if (found.FirstOrDefault(State.Party.Contains) is Character own)
        {
            problem = $"{own.Name} is one of the player's own.";
            return null;
        }

        if (found.FirstOrDefault(who => runner.Claims.DirectorOf(who) is not null) is Character away)
        {
            problem = $"{away.Name} isn't here: a group directs them.";
            return null;
        }

        problem = found.Count == 0 ? "nobody there can fight." : null;
        return found.Count == 0 ? null : found;
    }

    /// <summary>
    /// Fights people who already exist, with whoever <paramref name="encounter"/> adds, if there is one. They fight as
    /// themselves, and what happens to them stays: afterwards they are where they were, as the fight left them.
    /// </summary>
    internal Definition? StartFightWith(Definition? evt, Definition? encounter, List<Character> opponents, Definition combat, DiceRoller dice, List<PlayFact> facts, DynamicCombatOptions? options = null)
    {
        if (encounter is null)
        {
            string name = opponents.Count > 0
                ? (opponents[0].Party is CharacterParty party && opponents.All(who => who.Party == party) ? party.Name : opponents[0].Name)
                : "Mirror Duel";
            string json = new JsonObject { ["type"] = "encounter", ["id"] = "against", ["name"] = name, ["members"] = new JsonArray() }.ToJsonString();
            encounter = Rules.CompileInlineDefinition("encounter", json, out string? problem) ?? throw new InvalidOperationException(problem);
        }

        return StartFight(evt, encounter, combat, dice, facts, opponents, options);
    }

    private List<Character> ResolveSideZeroParty(Definition? evt, DynamicCombatOptions? options, out bool subset)
    {
        subset = false;
        List<Character> chosen = [];
        void AddToken(string token)
        {
            if (string.Equals(token, "selected", StringComparison.OrdinalIgnoreCase))
            {
                if (State.Party.Count > 0)
                {
                    int idx = Math.Clamp(State.SelectedMember ?? 1, 1, State.Party.Count);
                    Character picked = State.Party[idx - 1];
                    if (!chosen.Contains(picked)) chosen.Add(picked);
                }

                return;
            }

            if (int.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int slot)
                && slot >= 1 && slot <= State.Party.Count)
            {
                Character picked = State.Party[slot - 1];
                if (!chosen.Contains(picked)) chosen.Add(picked);
                return;
            }

            if (State.Party.FirstOrDefault(m => string.Equals(m.Id, token, StringComparison.Ordinal)) is Character byId
                && !chosen.Contains(byId))
            {
                chosen.Add(byId);
            }
        }

        if (evt is not null)
        {
            if (evt.Json.TryGetProperty("member", out JsonElement memEl) && memEl.ValueKind != JsonValueKind.Null)
            {
                subset = true;
                AddToken(memEl.ValueKind == JsonValueKind.Number
                    ? memEl.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : memEl.GetString() ?? "");
            }
            else if (evt.Json.TryGetProperty("party_members", out JsonElement pmEl) && pmEl.ValueKind == JsonValueKind.Array && pmEl.GetArrayLength() > 0)
            {
                subset = true;
                foreach (JsonElement slotEl in pmEl.EnumerateArray())
                {
                    AddToken(slotEl.ValueKind == JsonValueKind.Number
                        ? slotEl.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : slotEl.GetString() ?? "");
                }
            }
        }

        if (!subset && options?.PartyMemberIds is { Count: > 0 } optMembers)
        {
            subset = true;
            foreach (string token in optMembers)
            {
                AddToken(token);
            }
        }

        return subset && chosen.Count > 0 ? chosen : [.. State.Party];
    }

    internal Definition? StartFight(Definition? evt, Definition encounter, Definition combat, DiceRoller dice, List<PlayFact> facts, IReadOnlyList<Character>? opponents = null, DynamicCombatOptions? options = null)
    {
        if (State.PendingCombat is not null)
        {
            throw new InvalidOperationException("A campaign combat is already pending.");
        }

        if (runner.TryFlushExplorationTurnUpkeepBeforeFight(dice, facts) && State.Ended)
        {
            return null;
        }

        List<Character> partyRoster = ResolveSideZeroParty(evt, options, out bool subsetParty);
        bool includeCompanions = evt?.Json.TryGetProperty("include_companions", out JsonElement icEvt) == true && icEvt.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? icEvt.GetBoolean()
            : options?.IncludeCompanions ?? !subsetParty;
        bool mirrorOpponents = (evt?.Json.TryGetProperty("mirror", out JsonElement mirEvt) == true && mirEvt.ValueKind == JsonValueKind.True)
            || options?.Mirror == true;

        // Whoever came for one of them stands by them.
        List<Character> beside = includeCompanions
            ? runner.Temporaries.Companions([.. partyRoster]).Where(character => opponents?.Contains(character) != true).ToList()
            : [];
        if (opponents is not null)
        {
            opponents = [.. opponents, .. runner.Temporaries.Companions(opponents).Except(beside)];
        }

        long combatSequence = checked(++CombatDomain.StateOf(State.Domains).Sequence);
        // Every campaign fight draws from its own keyed scope, so the same seed
        // rolls the same fight whether members are manual or automatic, and a
        // saved fight resumes without replaying the caller's command stream.
        DiceRoller combatDice = dice.Keyed(State.Seed, CombatScope(evt ?? encounter, combatSequence));

        Pack? sharedPack = runner.Packs.Shared ? State.Inventory : null;
        List<Combatant> party = partyRoster.Select(character => Combatant.FromCharacter(Rules, character, sharedPack)).ToList();
        if (CombatRunner.BoardWidth(combat) is not null)
        {
            // A fight on boards stands the party on its formation's board, where it has one: each
            // member at its position, on the row of its line (the leading line is row 1). Without
            // a formation the party is laid out from its order, as every other side is.
            for (int index = 0; index < party.Count; index++)
            {
                if (PartyFormation.PositionOf(runner, partyRoster[index]) is FormationPosition position && runner.FormationRow(partyRoster[index]) is int row)
                {
                    party[index].Board = (position.X, position.Y);
                    party[index].ExplicitRow = row + 1;
                }
            }
        }

        party.AddRange(beside.Select(character => Combatant.FromCharacter(Rules, character)));

        List<Combatant> standing = [.. (opponents ?? []).Select(character => Combatant.FromCharacter(Rules, character))];
        foreach (IGrouping<CharacterParty?, Combatant> group in standing.GroupBy(member => member.Character.Party))
        {
            if (CombatRunner.BoardWidth(combat) is not null && group.Key?.Formation is Definition formation)
            {
                FormationShape.Read(Rules, formation).Stand([.. group]);
            }
        }

        CharacterCollection characters = State.Characters.AllCharacters;
        long nextNumber = characters.Ids.NextNumber;
        List<string> created = [];
        List<CombatSide> sides;
        DynamicCombatOptions? normalizedOptions = options is { IsEmpty: false } ? options : null;
        bool inPlace = AreaCombatProjector.UsesInPlaceLayout(State.Campaign, combat, encounter, normalizedOptions);
        bool excludedOutOfWindow = false;
        CombatAreaOrigin? areaOrigin = null;
        ProjectedBattlefield? projected = null;
        Dictionary<string, Cell>? combatantStarts = null;
        Cell? inPlacePartyAnchor = null;
        Cell? inPlaceEnemyAnchor = null;

        if (inPlace && combat.Json.TryGetProperty("field", out JsonElement inPlaceFieldEl))
        {
            int width = inPlaceFieldEl.GetProperty("width").GetInt32();
            int height = inPlaceFieldEl.GetProperty("height").GetInt32();
            int originX = State.X;
            int originY = State.Y;
            float partyZ = (float)runner.Grid.GroundAt(State.Area, originX + 0.5, originY + 0.5);
            if (ContinuousWorldDomain.IsActive(State))
            {
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(State.Domains);
                originX = (int)Math.Floor(pose.X);
                originY = (int)Math.Floor(pose.Y);
                partyZ = (float)pose.Z;
            }

            // Collect live world cells of all in-area `against` opponents so we can frame the combat window
            // around both the party and live opponents without teleporting/clamping them (#13375 R13375-4 & R13375-10).
            CampaignContext lookupCtx = new(runner, dice, facts);
            List<(Combatant Enemy, int WorldX, int WorldY, float WorldZ)> opponentWorldCells = [];
            int minX = originX;
            int maxX = originX;
            int minY = originY;
            int maxY = originY;
            foreach (Combatant enemy in standing)
            {
                if (Whereabouts.Of(lookupCtx, enemy.Character) is Whereabouts pos
                    && string.Equals(pos.Area, State.Area.QualifiedId, StringComparison.Ordinal))
                {
                    float ez = (float)pos.Z;
                    opponentWorldCells.Add((enemy, pos.CellX, pos.CellY, ez));
                    int candMinX = Math.Min(minX, pos.CellX);
                    int candMaxX = Math.Max(maxX, pos.CellX);
                    int candMinY = Math.Min(minY, pos.CellY);
                    int candMaxY = Math.Max(maxY, pos.CellY);
                    if (candMaxX - candMinX < width && candMaxY - candMinY < height)
                    {
                        minX = candMinX;
                        maxX = candMaxX;
                        minY = candMinY;
                        maxY = candMaxY;
                    }
                }
            }

            int? fixedOriginX = null;
            int? fixedOriginY = null;
            if (minX != maxX || minY != maxY)
            {
                int areaW = State.Area.Json.TryGetProperty("terrain", out _)
                    ? AreaTerrain.Of(Rules, runner, State.Area).Width
                    : AutoTiler.IsTopDownView(State.Area) && Rules.AreaTilemaps.TryGetValue(State.Area, out ResolvedTilemap? tm)
                        ? tm.Width
                        : runner.Grid.Map(State.Area).Width;
                int areaH = State.Area.Json.TryGetProperty("terrain", out _)
                    ? AreaTerrain.Of(Rules, runner, State.Area).Height
                    : AutoTiler.IsTopDownView(State.Area) && Rules.AreaTilemaps.TryGetValue(State.Area, out ResolvedTilemap? tmH)
                        ? tmH.Height
                        : runner.Grid.Map(State.Area).Height;

                int startX = Math.Clamp(((minX + maxX + 1) - width) / 2, maxX - width + 1, minX);
                int startY = Math.Clamp(((minY + maxY + 1) - height) / 2, maxY - height + 1, minY);
                if (areaW >= width)
                {
                    startX = Math.Clamp(startX, 0, areaW - width);
                }

                if (areaH >= height)
                {
                    startY = Math.Clamp(startY, 0, areaH - height);
                }

                fixedOriginX = startX;
                fixedOriginY = startY;
            }

            projected = AreaCombatProjector.ProjectInPlace(
                runner,
                State.Area,
                LiveMap(State.Area),
                originX,
                originY,
                width,
                height,
                fixedOriginX,
                fixedOriginY);
            areaOrigin = new CombatAreaOrigin(
                State.Area.QualifiedId,
                originX,
                originY,
                State.Facing,
                projected.WorldOriginX,
                projected.WorldOriginY,
                InPlace: true,
                CellSize: projected.CellSize);

            combatantStarts = new Dictionary<string, Cell>(StringComparer.Ordinal);
            Cell rawPartyCell = projected.CellForWorld(originX, originY, partyZ);
            Cell partyCell = new(
                Math.Clamp(rawPartyCell.X, 0, width - 1),
                Math.Clamp(rawPartyCell.Y, 0, height - 1),
                rawPartyCell.Floor);
            inPlacePartyAnchor = partyCell;
            if (party.Count > 0 && !string.IsNullOrEmpty(party[0].Id))
            {
                combatantStarts[party[0].Id] = partyCell;
            }

            // Exclude out-of-window live area NPCs from local combat when other opponents are in range
            // so distant actors never fight at invented cells or teleport on move/defeat (#13375 R13375-10).
            HashSet<Combatant> outOfWindowOpponents = [];
            int inWindowOpponentCount = 0;
            foreach ((Combatant enemy, int ex, int ey, float ez) in opponentWorldCells)
            {
                int lx = ex - projected.WorldOriginX;
                int ly = ey - projected.WorldOriginY;
                if (lx >= 0 && ly >= 0 && lx < width && ly < height)
                {
                    inWindowOpponentCount++;
                    Cell enemyCell = projected.CellForWorld(ex, ey, ez);
                    if (!string.IsNullOrEmpty(enemy.Id))
                    {
                        combatantStarts[enemy.Id] = enemyCell;
                    }

                    inPlaceEnemyAnchor ??= enemyCell;
                }
                else
                {
                    outOfWindowOpponents.Add(enemy);
                }
            }

            // Always exclude out-of-window live area NPCs from local combat so distant actors NEVER deploy
            // at invented cells or teleport on move/defeat (even when all `against` opponents are distant) (#13375 R13375-10 & R13375-11).
            if (outOfWindowOpponents.Count > 0)
            {
                excludedOutOfWindow = true;
                standing.RemoveAll(outOfWindowOpponents.Contains);
                if (created is { Count: > 0 })
                {
                    foreach (Combatant removed in outOfWindowOpponents)
                    {
                        created.Remove(removed.Character.Id);
                    }
                }
            }

            if (inPlaceEnemyAnchor is null)
            {
                (int fx, int fy) = Facings.Step(State.Facing);
                int stepDist = Math.Min(3, Math.Max(1, Math.Min(width, height) / 3));
                inPlaceEnemyAnchor = new Cell(
                    Math.Clamp(partyCell.X + (fx * stepDist), 0, width - 1),
                    Math.Clamp(partyCell.Y + (fy * stepDist), 0, height - 1),
                    partyCell.Floor);
            }
        }
        else if (AreaCombatProjector.UsesAreaLayout(State.Campaign, combat, encounter, normalizedOptions))
        {
            areaOrigin = new CombatAreaOrigin(State.Area.QualifiedId, State.X, State.Y, State.Facing);
            if (combat.Json.TryGetProperty("field", out JsonElement fieldEl))
            {
                projected = AreaCombatProjector.Project(
                    Rules,
                    State.Area,
                    StructuralMap(State.Area),
                    areaOrigin.Value.X,
                    areaOrigin.Value.Y,
                    areaOrigin.Value.Facing,
                    fieldEl.GetProperty("width").GetInt32(),
                    fieldEl.GetProperty("height").GetInt32(),
                    State.TileOverridesIn(State.Area));
            }
        }

        CombatSetup? setup = Setup(evt, normalizedOptions, combatantStarts, inPlacePartyAnchor, inPlaceEnemyAnchor, allowDisengage: inPlace);
        _combatDice = combatDice;
        try
        {
            List<Combatant> made = Encounters.Spawn(Rules, encounter, combatDice, (definition, name, level) => Make(definition, name, level, created), runner.Operations.Scope());
            if (mirrorOpponents)
            {
                foreach (Character src in partyRoster)
                {
                    Character clone = src.Copy();
                    clone.Name = $"{src.Name} (Mirror)";
                    clone.Durable.Dead = false;
                    foreach (TrackValue track in clone.Tracks.Values)
                    {
                        if (track.Max is decimal max)
                        {
                            track.Current = max;
                        }
                    }

                    clone.CombatControlPreference = CombatControlMode.Automatic;
                    if (clone.Template is not null)
                    {
                        State.Characters.AllCharacters.AddNumbered(clone);
                    }
                    else
                    {
                        State.Characters.AllCharacters.Add(clone);
                    }

                    created.Add(clone.Id);
                    Combatant mirrorFighter = Combatant.FromCharacter(Rules, clone);
                    mirrorFighter.Controller = CombatControlMode.Automatic;
                    made.Add(mirrorFighter);
                }
            }

            // Only abort without starting a fight when out-of-window in-place exclusion emptied the opponent side;
            // ordinary encounters whose conditional groups legitimately spawn zero members still resolve normally (#13375 R13375-15).
            if (inPlace && excludedOutOfWindow && standing.Count + made.Count == 0)
            {
                Remove(created);
                characters.Ids.NextNumber = nextNumber;
                _combatDice = null;
                facts.Add(new TextFact("No opponents are within local combat range."));
                return null;
            }

            sides = Encounters.Distinct([new CombatSide("Party", party), new CombatSide(encounter.Name, [.. standing, .. made])]);
            foreach (Combatant enemy in made)
            {
                enemy.Character.Name = enemy.Name;
            }

            // Hold world positions and hand condition turn timers to combat ONLY for actual confirmed participants (#13375 R13375-14).
            foreach (Character other in beside.Concat(standing.Select(member => member.Character)))
            {
                runner.Actors.KeepPlace(other);
            }

            foreach (Conditions.ActiveCondition held in sides.SelectMany(side => side.Members).SelectMany(member => member.Character.ActiveConditions.Entries))
            {
                // The fight's turns run it from here.
                held.NextTurnMs = null;
            }

            _combat = CombatRunner.Create(Rules, combat, sides, combatDice, encounter, setup, projected);
        }
        catch
        {
            // Nobody has seen these characters or their numbers.
            Remove(created);
            characters.Ids.NextNumber = nextNumber;
            throw;
        }

        _combat.CollectBehaviorTraces = runner.CollectCombatBehaviorTraces;
        _combat.Domains = State.Domains;
        _combat.HookContext = hookFacts => new CampaignContext(runner, _combatDice, hookFacts);
        _combat.World = this;
        ApplyDefaultControllers(_combat);
        PendingCombatState pending = new()
        {
            Event = evt,
            Encounter = encounter,
            Combat = combat,
            Continuation = _combat.Capture(),
            AreaOrigin = areaOrigin,
            Options = normalizedOptions,
        };
        pending.Created.AddRange(created);
        pending.Participants.AddRange(Sources(_combat.Sides));
        pending.Members.AddRange(Members(combat, _combat.Sides).Select(ToPendingMember));
        State.PendingCombat = pending;
        RememberFighters();

        List<PlayFact> outerFacts = _facts;
        bool wasRunning = _running;
        _facts = facts;
        _running = true;
        try
        {
            _combat.Start(CombatRunner.RoundLimit(combat));
        }
        catch
        {
            Reload(dice.Random);
            throw;
        }
        finally
        {
            _facts = outerFacts;
            _running = wasRunning;
        }

        if (State.Ended)
        {
            DropFight();
            return null;
        }

        SyncPendingCombat(pending);
        return _combat.Phase == CombatPhase.Ended ? CompleteCombat(combatDice, facts) : null;
    }

    internal void SyncPendingCombatIfActive()
    {
        if (_combat is not null && State.PendingCombat is PendingCombatState pending)
        {
            _combat.RefreshSheets();
            SyncPendingCombat(pending);
        }
    }

    private void SyncPendingCombat(PendingCombatState pending)
    {
        RememberFighters();
        pending.Continuation = _combat!.Capture();
        if (pending.Participants.Count != pending.Continuation.Combatants.Count)
        {
            pending.Participants.Clear();
            pending.Participants.AddRange(Sources(_combat.Sides));
            pending.Members.Clear();
            pending.Members.AddRange(Members(pending.Combat, _combat.Sides).Select(ToPendingMember));
        }
    }

    private string CombatScope(Definition owner, long combatSequence) => $"tales.campaign.combat.{combatSequence}.{owner.QualifiedId}";

    private void ApplyDefaultControllers(CombatRunner combat)
    {
        IReadOnlyList<CombatSide> sides = combat.Sides;
        foreach (CombatSide side in sides)
        {
            foreach (Combatant member in side.Members)
            {
                member.Controller = State.Party.Contains(member.Character) ? PartyCombatControl(member.Character) : CombatControlMode.Automatic;
            }
        }
    }

    private CombatControlMode PartyCombatControl(Character? character)
    {
        if (character?.CombatControlPreference is CombatControlMode preference)
        {
            return preference;
        }

        if (character?.Template?.TryGet("combat.control", out JsonElement control) == true
            && control.ValueKind == JsonValueKind.String)
        {
            return control.GetString() switch
            {
                "automatic" => CombatControlMode.Automatic,
                "manual" => CombatControlMode.Manual,
                _ => runner.DefaultCombatControl,
            };
        }

        return runner.DefaultCombatControl;
    }

    private List<PendingCombatantSource> Sources(IReadOnlyList<CombatSide> sides)
    {
        List<PendingCombatantSource> sources = [];
        for (int side = 0; side < sides.Count; side++)
        {
            foreach (Combatant member in sides[side].Members)
            {
                sources.Add(new PendingCombatantSource(member.Id, side, member.Name));
            }
        }

        return sources;
    }

    private static PendingFightMember ToPendingMember(FightMember member) => new(
        member.Name,
        member.Side,
        member.Template?.QualifiedId,
        member.Class?.QualifiedId,
        member.Start,
        member.Max,
        member.Position);

    private Definition? CompleteCombat(DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingCombat is not PendingCombatState pending || _combat is null)
        {
            return null;
        }

        if (pending.Finalized)
        {
            return null;
        }

        CombatResult result = _combat.Result();
        EndFightConditions(result.Sides.SelectMany(side => side.Members).Select(member => member.Character), facts);

        // When everyone has fallen nobody has won, and the party has lost.
        bool allFell = result.Winner is null && result.FledSide is null && result.SurrenderedSide is null && result.Sides[0].Members.All(member => member.Defeated);
        bool enemyFleeWins = result.FledSide == 1
            && pending.Combat.Json.TryGetProperty("enemy_flee_wins", out JsonElement efw)
            && efw.ValueKind == JsonValueKind.True;
        bool drawFlees = result.Winner is null && !allFell && result.SurrenderedSide is null
            && ((pending.Event?.Json.TryGetProperty("flee_on_draw", out JsonElement draw) == true && draw.GetBoolean())
                || pending.Options?.FleeOnDraw == true);
        FightOutcome outcome = result.SurrenderedSide is not null
            ? FightOutcome.Surrendered
            : enemyFleeWins
                ? FightOutcome.Won
                : result.FledSide is not null || drawFlees
                    ? FightOutcome.Fled
                    : result.Winner switch
                    {
                        0 => FightOutcome.Won,
                        null when !allFell => FightOutcome.Undecided,
                        _ => FightOutcome.Lost,
                    };
        List<FightMember> members = pending.Members
            .Select((member, index) => ToFightMember(member, index < pending.Participants.Count ? pending.Participants[index].Id : null))
            .ToList();
        pending.Ended = result.Sides.SelectMany(side => side.Members).Select(member => member.Character.Copy()).ToList();
        facts.Add(new FightFact(pending.Encounter.Name, result.Track, members, result.Facts, outcome, result.FledSide, _combat.Observe(), pending, result.SurrenderedSide));

        if (result.TriggerVariableChanges is { Count: > 0 } triggerVars)
        {
            foreach (CombatTriggerVariable change in triggerVars)
            {
                runner.SetVariable(change.VariableId, change.AreaScoped, change.Value, facts);
            }
        }

        bool isInPlaceInArea = pending.AreaOrigin is { InPlace: true } inPlaceOriginForCorpses
            && string.Equals(State.Area.QualifiedId, inPlaceOriginForCorpses.AreaId, StringComparison.Ordinal);

        // In-place combat preserves felled spawned encounter enemies (non-summons) as loot-bearing world corpses at their exact final cells (#13375 R13375-2).
        HashSet<string> inPlaceSpawnedCorpses = new(StringComparer.Ordinal);
        if (isInPlaceInArea)
        {
            foreach (Combatant member in result.Sides.Skip(1).Take(1).SelectMany(side => side.Members))
            {
                if (member.Defeated && !member.Escaped
                    && member.Creature.Position is not null
                    && pending.Created.Contains(member.Character.Id)
                    && !member.Summoned
                    && TemporaryCharacters.Of(member.Character) is null)
                {
                    inPlaceSpawnedCorpses.Add(member.Character.Id);
                }
            }
        }

        // An enemy pays as who it is, whatever shape it fell in, and once until it stands again.
        List<(Character Who, Definition Template, bool Felled)> enemies = result.Sides.Skip(1).Take(1).SelectMany(side => side.Members)
            .Where(member => member.Character.Template?.Type == DefinitionTypes.Character)
            .Select(member => (member.Character, member.Character.Template!, member.Defeated && !member.Escaped && !member.Character.Durable.SpoilsPaid))
            .ToList();
        // Whoever was there before the fight (or fell in an in-place fight) lies where they fell, with their belongings on them.
        List<Character> lying = [.. enemies
            .Where(enemy => enemy.Felled
                && (inPlaceSpawnedCorpses.Contains(enemy.Who.Id)
                    || (!pending.Created.Contains(enemy.Who.Id) && Whereabouts.Of(new CampaignContext(runner, dice, facts), enemy.Who) is not null)))
            .Select(enemy => enemy.Who)];
        foreach ((Character who, _, _) in enemies.Where(enemy => enemy.Felled))
        {
            who.Durable.SpoilsPaid = true;
        }

        List<Definition> felled = enemies.Where(enemy => enemy.Felled).Select(enemy => enemy.Template).ToList();
        decimal earned = felled.Sum(CharacterDefinitions.ExperienceFor);
        if (earned > 0)
        {
            List<Character> sideZeroRecipients = result.Sides[0].Members.Select(member => member.Character).ToList();
            runner.Advancement.Award(pending.Event ?? pending.Encounter, pending.Event is null ? "$" : "$.encounter", earned, false, result.Sides[0].Members.Select(member => !member.Defeated).ToList(), dice, facts, distributionSource: "combat", to: sideZeroRecipients);
        }

        // Those who were there before the fight earn as the party does, for whoever they felled.
        List<Combatant> theirs = [.. result.Sides.Skip(1).Take(1).SelectMany(side => side.Members).Where(member => !pending.Created.Contains(member.Character.Id))];
        List<Character> beaten = [.. result.Sides[0].Members.Where(member => member.Defeated && !member.Escaped && !member.Character.Durable.SpoilsPaid).Select(member => member.Character)];
        beaten.ForEach(who => who.Durable.SpoilsPaid = true);
        decimal worth = beaten.Sum(who => who.Template is Definition template ? CharacterDefinitions.ExperienceFor(template) : 0);
        if (worth > 0 && theirs.Count > 0)
        {
            runner.Advancement.Award(pending.Event ?? pending.Encounter, pending.Event is null ? "$" : "$.encounter", worth, false, theirs.Select(member => !member.Defeated).ToList(), dice, facts, distributionSource: "combat", to: theirs.Select(member => member.Character).ToList());
        }

        if (outcome == FightOutcome.Won || (outcome == FightOutcome.Surrendered && result.SurrenderedSide == 1))
        {
            List<Definition> lootTables = [];
            if (pending.Encounter.Json.TryGetProperty("loot_table", out _))
            {
                lootTables.Add(Rules.Reference(pending.Encounter, "$.loot_table"));
            }

            if (pending.Options?.LootTable is string optLtId
                && Rules.Find(LootDomain.Type, optLtId, out _) is Definition optLtDef
                && !lootTables.Contains(optLtDef))
            {
                lootTables.Add(optLtDef);
            }

            lootTables.AddRange(CharacterDefinitions.LootTables(Rules, enemies.Where(enemy => enemy.Felled && !lying.Contains(enemy.Who)).Select(enemy => enemy.Template)));
            foreach (Character body in lying)
            {
                runner.Loot.RollOnto(body, dice);
            }

            bool deferLoot = (pending.Event?.Json.TryGetProperty("defer_loot", out JsonElement deferEl) == true && deferEl.GetBoolean())
                || pending.Options?.DeferLoot == true;
            if (isInPlaceInArea && !deferLoot && lootTables.Count > 0 && lying.Count > 0)
            {
                // Place encounter-level loot directly on a fallen enemy corpse at its final world cell in in-place fights (#13375 R13375-2).
                foreach (Definition encounterTable in lootTables)
                {
                    runner.Loot.RollTableOnto(encounterTable, lying[0], dice);
                }

                lootTables.Clear();
            }

            List<ItemCopy> lootDrops = [];
            if (result.DroppedItems is { Count: > 0 } droppedItems)
            {
                foreach (CombatDroppedItem drop in droppedItems)
                {
                    if (string.Equals(drop.Destination, "floor", StringComparison.OrdinalIgnoreCase))
                    {
                        (int dropX, int dropY) = isInPlaceInArea && pending.AreaOrigin is { InPlace: true } dropOrigin && drop.Cell is Cell dropCell
                            ? (dropOrigin.WorldOriginX + dropCell.X, dropOrigin.WorldOriginY + dropCell.Y)
                            : (State.X, State.Y);
                        State.Features.FloorItems.Add(new FloorItem
                        {
                            Area = State.Area,
                            X = dropX,
                            Y = dropY,
                            Copy = drop.Copy,
                            Count = 1,
                        });
                    }
                    else
                    {
                        lootDrops.Add(drop.Copy);
                    }
                }
            }

            if (deferLoot)
            {
                State.PendingLootTables.AddRange(lootTables);
                State.PendingLootItems.AddRange(lootDrops);
                lootTables.Clear();
                lootDrops.Clear();
            }

            runner.Loot.RollLootTables(
                lootTables,
                dice,
                facts,
                enemies.Where(enemy => enemy.Felled && !lying.Contains(enemy.Who)).Select(enemy => enemy.Who).ToList(),
                extraItems: lootDrops.Count > 0 ? lootDrops : null);
        }

        pending.Finalized = true;
        Definition? next = null;
        if (pending.Event is Definition combatEvt)
        {
            if (combatEvt.Json.GetProperty("kind").GetString() == "rest" && combatEvt.Json.TryGetProperty("ambush", out JsonElement ambushEl))
            {
                string? outcomeField = outcome switch
                {
                    FightOutcome.Won => "on_win",
                    FightOutcome.Fled => "on_flee",
                    FightOutcome.Lost => "on_lose",
                    _ => null,
                };
                if (outcomeField is not null && ambushEl.TryGetProperty(outcomeField, out _))
                {
                    next = Rules.Reference(combatEvt, $"$.ambush.{outcomeField}");
                }
            }
            else
            {
                next = outcome switch
                {
                    FightOutcome.Won => runner.Chain.Next(combatEvt, "$.on_win"),
                    FightOutcome.Undecided => runner.Chain.Next(combatEvt, "$.on_draw"),
                    FightOutcome.Fled => runner.Chain.Next(combatEvt, "$.on_flee"),
                    FightOutcome.Surrendered => combatEvt.Json.TryGetProperty("on_surrender", out _)
                        ? runner.Chain.Next(combatEvt, "$.on_surrender")
                        : (result.SurrenderedSide == 1
                            ? runner.Chain.Next(combatEvt, "$.on_win")
                            : (combatEvt.Json.TryGetProperty("on_lose", out _) ? runner.Chain.Next(combatEvt, "$.on_lose") : null)),
                    _ => combatEvt.Json.TryGetProperty("on_lose", out _) ? runner.Chain.Next(combatEvt, "$.on_lose") : null,
                };
            }
        }
        else if (pending.Options is DynamicCombatOptions dynamicOptions)
        {
            string? nextEventId = outcome switch
            {
                FightOutcome.Won => dynamicOptions.OnWin,
                FightOutcome.Undecided => dynamicOptions.OnDraw,
                FightOutcome.Fled => dynamicOptions.OnFlee,
                FightOutcome.Surrendered => dynamicOptions.OnSurrender
                    ?? (result.SurrenderedSide == 1 ? dynamicOptions.OnWin : dynamicOptions.OnLose),
                _ => dynamicOptions.OnLose,
            };
            if (nextEventId is not null)
            {
                next = Rules.Find(DefinitionTypes.Event, nextEventId, out _);
            }
        }
        foreach (Character character in pending.Created.Select(State.Characters.AllCharacters.Find).OfType<Character>().Except(Staying(pending.Created)).ToList())
        {
            runner.Temporaries.Raise(new CampaignContext(runner, dice, facts), character, TemporaryCharacters.FightOver);
        }

        bool nonLethal = (pending.Event?.Json.TryGetProperty("non_lethal", out JsonElement nlEl) == true && nlEl.ValueKind == JsonValueKind.True)
            || pending.Options?.NonLethal == true;
        if (nonLethal)
        {
            // Restore fallen non-lethal participants BEFORE DropFight / LeaveIfDead so `fallen: "left"` never removes them from the party!
            Evaluator reviveEval = new(Rules, null);
            foreach (Combatant member in result.Sides[0].Members)
            {
                if (member.Defeated && !member.Escaped)
                {
                    member.Character.Durable.Dead = false;
                    Creature creature = member.Character.ToLiveCreature(member.Character.Name);
                    decimal current = creature.Track(result.Track.Id).Current ?? 0m;
                    if (current < 1m)
                    {
                        TrackOperations.Set(reviveEval, creature, result.Track, 1m);
                    }
                }
            }
        }

        if (pending.AreaOrigin is { InPlace: true } inPlaceOrigin
            && string.Equals(State.Area.QualifiedId, inPlaceOrigin.AreaId, StringComparison.Ordinal))
        {
            SyncInPlacePositionsAfterCombat(inPlaceOrigin, pending, result, outcome, nonLethal, inPlaceSpawnedCorpses);
            if (inPlaceSpawnedCorpses.Count > 0)
            {
                // Keep felled spawned encounter enemies in AllCharacters as lootable world corpses instead of deleting them in DropFight (#13375 R13375-2).
                pending.Created.RemoveAll(inPlaceSpawnedCorpses.Contains);
            }
        }

        DropFight();

        // The fight's turns ran its fighters' conditions; from here the clock does.
        List<Character> remaining = [.. State.Party.Union(result.Sides.SelectMany(side => side.Members).Select(member => member.Character)).Where(character => State.Characters.AllCharacters.Find(character.Id) == character)];
        foreach (Character character in remaining)
        {
            Systemic.SystemicDomain.SyncClockIndex(State, character);
            runner.Parties.LeaveIfDead(character, dice, facts);
        }

        LayDownHere(remaining);
        List<Combatant> enemyCombatants = result.Sides.Skip(1).Take(1).SelectMany(side => side.Members).ToList();
        List<string> present = enemies.Select(enemy => enemy.Template.QualifiedId).ToList();
        List<string> defeated = felled.Select(template => template.QualifiedId).ToList();
        List<string> enemyIds = enemyCombatants.Select(member => member.Character.Id).ToList();
        List<string> defeatedEnemyIds = enemyCombatants
            .Where(member => member.Defeated && !member.Escaped)
            .Select(member => member.Character.Id)
            .ToList();
        string? combatTag = pending.Options?.Tag
            ?? (pending.Event?.Json.TryGetProperty("tag", out JsonElement tagEl) == true && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString()
                : null);
        string outcomeText = outcome switch
        {
            FightOutcome.Won => "win",
            FightOutcome.Lost => "lose",
            FightOutcome.Fled => "flee",
            FightOutcome.Surrendered => "surrender",
            _ => "draw",
        };
        runner.Context(dice, facts).Raise(
            Sdk.RpgHooks.CombatEnded,
            new Sdk.CombatEndedRaised(
                State.Area.QualifiedId,
                pending.Encounter.QualifiedId,
                outcomeText,
                result.Rounds,
                present,
                defeated,
                EncounterName: pending.Encounter.Name,
                Tag: combatTag,
                EnemyIds: enemyIds,
                DefeatedEnemyIds: defeatedEnemyIds,
                FledSide: result.FledSide,
                SurrenderedSide: result.SurrenderedSide));

        if (outcome != FightOutcome.Lost && result.TriggerEventIds is { Count: > 0 } triggerEventIds)
        {
            List<Definition> queued = [];
            foreach (string triggerEventId in triggerEventIds)
            {
                if (Rules.Find(DefinitionTypes.Event, triggerEventId, out _) is Definition triggerEvt)
                {
                    queued.Add(triggerEvt);
                }
            }

            if (next is not null)
            {
                queued.Add(next);
                next = null;
            }

            if (queued.Count > 0)
            {
                State.PendingEvents.InsertRange(0, queued.Select(evt => new PendingEvent(evt)));
                runner.Chain.RunQueued(dice, facts);
            }
        }

        bool partyDefeat = outcome == FightOutcome.Lost
            || (outcome == FightOutcome.Surrendered && result.SurrenderedSide == 0);
        if (partyDefeat && next is null)
        {
            State.PendingLootTables.Clear();
            State.PendingLootItems.Clear();
            if (nonLethal)
            {
                return null;
            }
            State.PendingEvents.Clear();
            State.CallStack.Clear();
            State.MemberLoops.Clear();
            if (runner.PartyStatus.TryRespawn(dice, facts))
            {
                return null;
            }

            if (State.Campaign.Json.TryGetProperty("wipe", out JsonElement wipe))
            {
                Definition hubArea = runner.PartyStatus.Strand(wipe, dice, facts);
                if (wipe.TryGetProperty("event", out _))
                {
                    next = Rules.Reference(State.Campaign, "$.wipe.event");
                }
                else
                {
                    if (runner.Grid.CellOf(hubArea, State.X, State.Y) is (JsonElement cell, int cellIndex) && cell.TryGetProperty("event", out _))
                    {
                        Definition entryEvent = Rules.Reference(hubArea, $"$.cells[{cellIndex}].event");
                        runner.Chain.Run(entryEvent, dice, facts);
                    }

                    if (runner.PartyStatus.NeedsEmptyPartyWipeFallback())
                    {
                        next = runner.PartyStatus.FindWipeFallbackTavern(hubArea);
                    }
                }
            }
            else
            {
                const string fallenText = "The party has fallen.";
                State.Ended = true;
                State.EndedText = fallenText;
                facts.Add(new EndedFact(fallenText));
                runner.PartyStatus.RaiseDefeated(State.Area, "ended", dice, facts);
            }
        }

        return next;
    }

    /// <summary>Has whoever fell against the player, and was on no map when they met, lie where the player is.</summary>
    private void LayDownHere(IEnumerable<Character> fighters)
    {
        if (runner.PartyAway)
        {
            return;
        }

        CampaignContext context = new(runner, null, []);
        foreach (Character fallen in fighters.Where(character => !State.Party.Contains(character) && DefeatedRule.Holds(Rules, character) && Whereabouts.Of(context, character) is null))
        {
            if (fallen.Party is not { Together: true } party)
            {
                Whereabouts.Set(runner, fallen, runner.Parties.PlayerPosition());
            }
            else if (!runner.Parties.Stands(party))
            {
                runner.Parties.Place(party, runner.Parties.PlayerPosition());
            }
        }
    }

    /// <summary>Ends the conditions its fighters bring out of a fight that last only as long as one (<c>"outside_combat": "end"</c>).</summary>
    private void EndFightConditions(IEnumerable<Character> fighters, List<PlayFact> facts)
    {
        foreach (Character character in fighters)
        {
            foreach (Definition condition in character.Conditions.Where(condition => Conditions.ActiveCondition.OutsideCombat(condition) == "end").ToList())
            {
                character.ActiveConditions.Remove(condition);
                if (State.Party.IndexOf(character) is >= 0 and int member)
                {
                    facts.Add(new SceneConditionFact(member + 1, character.Name, condition.Name, false));
                }
            }
        }
    }

    /// <summary>
    /// What the party and everyone else in the fight had when it was last committed, and who the campaign had
    /// created by then. The fight acts on the characters themselves, so this is what they go back to when what
    /// follows fails before it stands.
    /// </summary>
    private (List<(Character Live, Character Saved)> Characters, Pack Shared, int Created, long NextNumber)? _committed;

    private void RememberFighters()
    {
        IEnumerable<Character> fighters = _combat!.Sides.SelectMany(side => side.Members).Select(member => member.Character);
        Pack shared = new();
        shared.Replace(State.Inventory);
        _committed = (State.Party.Union(fighters).Select(character => (character, character.Copy())).ToList(), shared, State.PendingCombat!.Created.Count, State.Characters.Ids.NextNumber);
    }

    private void TakeBackUncommitted()
    {
        if (_committed is not var (characters, shared, created, nextNumber))
        {
            return;
        }

        List<string> all = State.PendingCombat!.Created;
        Remove(all.Skip(created));
        all.RemoveRange(created, all.Count - created);
        State.Characters.Ids.NextNumber = nextNumber;
        foreach ((Character live, Character saved) in characters)
        {
            saved.CopyInto(live);
            Systemic.SystemicDomain.SyncClockIndex(State, live);
        }

        State.Inventory.Replace(shared);
    }

    private FightMember ToFightMember(PendingFightMember member, string? id)
    {
        Definition? template = member.DefinitionId is string definitionId ? Rules.Find(DefinitionTypes.Character, definitionId, out _) : null;
        Definition? characterClass = member.ClassId is string classId ? Rules.Find(DefinitionTypes.Class, classId, out _) : null;
        return new FightMember(member.Name, member.Side, template, characterClass, member.Start, member.Max, member.Position, id);
    }

    /// <summary>
    /// Syncs the party's live exploration position and every persistent world NPC's coordinates (including
    /// fallen corpses &amp; loot) back onto the live world grid at the exact cells where an in-place fight ended (#13375).
    /// </summary>
    private void SyncInPlacePositionsAfterCombat(
        CombatAreaOrigin origin,
        PendingCombatState pending,
        CombatResult result,
        FightOutcome outcome,
        bool nonLethal,
        HashSet<string> inPlaceSpawnedCorpses)
    {
        Definition area = State.Area;
        bool isContinuous = ContinuousAreaConfig.IsContinuous(area);
        ProjectedBattlefield? projected = ProjectedBattlefieldFor(pending);
        int fieldWidth = pending.Combat.Json.TryGetProperty("field", out JsonElement fieldEl) ? fieldEl.GetProperty("width").GetInt32() : 0;
        int fieldHeight = pending.Combat.Json.TryGetProperty("field", out JsonElement fieldElH) ? fieldElH.GetProperty("height").GetInt32() : 0;

        double FloorHeightAt(int wx, int wy, int floor) => AreaCombatProjector.SampleWalkableFloor(
            projected,
            wx + 0.5f,
            wy + 0.5f,
            (x, y) => (float)runner.Grid.GroundAt(area, x, y),
            floor);

        // 1. Move the party to the surviving/disengaged leader's final combat cell (skipping only on full lethal wipe).
        bool partyWiped = (outcome == FightOutcome.Lost || (outcome == FightOutcome.Surrendered && result.SurrenderedSide == 0)) && !nonLethal;
        if (!partyWiped && result.Sides.Count > 0)
        {
            Combatant? leader = result.Sides[0].Members.FirstOrDefault(m => (!m.Defeated || m.Escaped) && m.Creature.Position is not null)
                ?? result.Sides[0].Members.FirstOrDefault(m => m.Creature.Position is not null);
            if (leader?.Creature.Position is Cell localCell)
            {
                int wx = origin.WorldOriginX + localCell.X;
                int wy = origin.WorldOriginY + localCell.Y;
                if (area.Json.TryGetProperty("terrain", out _))
                {
                    AreaTerrain terrain = AreaTerrain.Of(Rules, runner, area);
                    wx = Math.Clamp(wx, 0, Math.Max(0, terrain.Width - 1));
                    wy = Math.Clamp(wy, 0, Math.Max(0, terrain.Height - 1));
                }
                else
                {
                    AreaMap map = runner.Grid.Map(area);
                    if (map.Width > 0 && map.Height > 0)
                    {
                        wx = Math.Clamp(wx, 0, map.Width - 1);
                        wy = Math.Clamp(wy, 0, map.Height - 1);
                    }
                }

                State.X = wx;
                State.Y = wy;
                if (ContinuousWorldDomain.IsActive(State))
                {
                    ContinuousPoseState pose = ContinuousWorldDomain.StateOf(State.Domains);
                    double wz = FloorHeightAt(wx, wy, localCell.Floor);
                    pose.X = wx + 0.5;
                    pose.Y = wy + 0.5;
                    pose.Z = wz;
                }
            }
        }

        // Map participant IDs to their pre-Round-1 combat cells so distant out-of-window opponents that never moved keep their exact pre-fight world cell (#13375 R13375-4).
        Dictionary<string, Cell?> initialPositions = new(StringComparer.Ordinal);
        for (int i = 0; i < pending.Participants.Count && i < pending.Members.Count; i++)
        {
            initialPositions[pending.Participants[i].Id] = pending.Members[i].Position;
        }

        CampaignContext lookupCtx = new(runner, null, []);

        // 2. Sync every persistent world opponent (survivors AND fallen corpses) and felled spawned encounter corpses to their exact final world cell.
        HashSet<CharacterParty> movedParties = [];
        foreach (Combatant enemy in result.Sides.Skip(1).SelectMany(side => side.Members))
        {
            bool isSpawnedCorpse = inPlaceSpawnedCorpses.Contains(enemy.Character.Id);
            if ((!isSpawnedCorpse && pending.Created.Contains(enemy.Character.Id)) || enemy.Creature.Position is not Cell enemyLocal)
            {
                continue;
            }

            if (!isSpawnedCorpse
                && !enemy.Defeated
                && fieldWidth > 0
                && fieldHeight > 0
                && Whereabouts.Of(lookupCtx, enemy.Character) is Whereabouts pre
                && string.Equals(pre.Area, area.QualifiedId, StringComparison.Ordinal))
            {
                bool startedOutsideWindow = pre.CellX < origin.WorldOriginX
                    || pre.CellX >= origin.WorldOriginX + fieldWidth
                    || pre.CellY < origin.WorldOriginY
                    || pre.CellY >= origin.WorldOriginY + fieldHeight;
                if (startedOutsideWindow
                    && initialPositions.TryGetValue(enemy.Id, out Cell? initCell)
                    && initCell == enemyLocal)
                {
                    continue;
                }
            }

            int ewx = origin.WorldOriginX + enemyLocal.X;
            int ewy = origin.WorldOriginY + enemyLocal.Y;
            double ewz = FloorHeightAt(ewx, ewy, enemyLocal.Floor);
            SpatialVec3? worldPt = isContinuous ? new SpatialVec3(ewx + 0.5, ewy + 0.5, ewz) : null;
            CharacterPosition finalPos = new(area, ewx, ewy, State.Facing, worldPt);

            if (!enemy.Defeated && enemy.Character.Party is { Together: true } group && movedParties.Add(group))
            {
                runner.Parties.Place(group, finalPos);
            }

            Whereabouts.Set(runner, enemy.Character, finalPos);
        }
    }

    private CombatSetup Setup(
        Definition? evt,
        DynamicCombatOptions? options = null,
        IReadOnlyDictionary<string, Cell>? combatantStarts = null,
        Cell? defaultPartyAnchor = null,
        Cell? defaultEnemiesAnchor = null,
        bool allowDisengage = false)
    {
        bool antiMagic = runner.Grid.IsAntiMagicAtParty();
        Scope campaignScope = runner.Operations.Scope();
        bool allowSurrender = options?.OnSurrender is not null
            || (evt is not null && evt.Json.TryGetProperty("on_surrender", out _));
        if (evt is null)
        {
            List<Cell?> optStarts = [];
            Cell? pStart = options?.PartyStart ?? defaultPartyAnchor;
            Cell? eStart = options?.EnemiesStart ?? defaultEnemiesAnchor;
            if (pStart is not null || eStart is not null)
            {
                optStarts.Add(pStart);
                optStarts.Add(eStart);
            }

            if (options?.Surprise is string optSurprise)
            {
                int optSide = optSurprise == "party" ? 0 : 1;
                decimal optRounds = Math.Max(1, options.SurpriseRounds ?? 1);
                return new CombatSetup(optStarts, optSide, optRounds, antiMagic, campaignScope, allowSurrender, combatantStarts, allowDisengage);
            }

            return new CombatSetup(optStarts, AntiMagic: antiMagic, CampaignScope: campaignScope, AllowSurrender: allowSurrender, CombatantStarts: combatantStarts, AllowDisengage: allowDisengage);
        }

        List<Cell?> starts = [];
        Cell? party = GridExploration.Coordinate(evt, "$.party_start") ?? defaultPartyAnchor;
        Cell? enemies = GridExploration.Coordinate(evt, "$.enemies_start") ?? defaultEnemiesAnchor;
        if (party is not null || enemies is not null)
        {
            starts.Add(party);
            starts.Add(enemies);
        }

        if (!evt.Json.TryGetProperty("surprise", out JsonElement surprise))
        {
            return new CombatSetup(starts, AntiMagic: antiMagic, CampaignScope: campaignScope, AllowSurrender: allowSurrender, CombatantStarts: combatantStarts, AllowDisengage: allowDisengage);
        }

        int side = surprise.GetString() == "party" ? 0 : 1;
        decimal rounds = evt.Json.TryGetProperty("surprise_rounds", out JsonElement count) ? count.GetInt32() : 1;
        return new CombatSetup(starts, side, rounds, antiMagic, campaignScope, allowSurrender, combatantStarts, allowDisengage);
    }
}
