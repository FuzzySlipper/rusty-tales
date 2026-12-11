using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>The current live combat view, or null while campaign events run.</summary>
    public CombatObservation? Combat => _combat?.Observe();

    /// <summary>Loads a saved live combat when needed and observes it without advancing or drawing.</summary>
    public CombatObservation? ObserveCombat(ITalesRandom random)
    {
        if (_state.PendingCombat is null)
        {
            return null;
        }

        return InCombat(random, () => _combat!.Observe());
    }

    /// <summary>Submits one typed combat command through the campaign owner.</summary>
    public CampaignCombatCommandResult SubmitCombat(CombatCommand command, ITalesRandom random)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (_state.PendingCombat is null)
        {
            return NoCombat();
        }

        return InCombat(random, () =>
        {
            CombatCommandResult result = _combat!.Submit(command);
            return Committed(result.Accepted, result.Reason, result.Observation);
        });
    }

    /// <summary>Changes one combatant's controller without changing its turn or resources.</summary>
    public CampaignCombatCommandResult SetCombatController(string actorId, CombatControlMode mode, ITalesRandom random)
    {
        if (_state.PendingCombat is null)
        {
            return NoCombat();
        }

        return InCombat(random, () =>
        {
            if (!_combat!.SetController(actorId, mode))
            {
                return new CampaignCombatCommandResult(false, $"Unknown combatant '{actorId}'.", _combat.Observe(), []);
            }

            if (_combat.Sides.SelectMany(side => side.Members).FirstOrDefault(member => member.Id == actorId)?.Character is Character character)
            {
                character.CombatControlPreference = mode;
            }

            return Committed(true, null, _combat.Observe());
        });
    }

    /// <summary>Temporarily resolves one manual actor's current turn automatically.</summary>
    public CampaignCombatCommandResult StepCombatAutomatically(string actorId, ITalesRandom random)
    {
        if (_state.PendingCombat is null)
        {
            return NoCombat();
        }

        return InCombat(random, () =>
        {
            CombatCommandResult result = _combat!.StepAutomaticTurn(actorId);
            return Committed(result.Accepted, result.Reason, result.Observation);
        });
    }

    private CampaignCombatCommandResult NoCombat() => new(false, "No combat is waiting for a command.", NoCombatObservation(), []);

    /// <summary>
    /// Runs one step against the live fight, loading it from the save first
    /// when needed. A step that fails partway reloads the fight from its last
    /// committed continuation before the failure is reported.
    /// </summary>
    private T InCombat<T>(ITalesRandom random, Func<T> step)
    {
        EnsureCombat(random);
        try
        {
            T result = step();
            Domains.Tactics.PartyFormation.Settle(_rules, _state);
            return result;
        }
        catch
        {
            _combat = null;
            _combatDice = null;
            EnsureCombat(random);
            throw;
        }
    }

    /// <summary>After an accepted command: saves the fight's continuation and, once it has ended, completes it and runs its outcome chain.</summary>
    private CampaignCombatCommandResult Committed(bool accepted, string? reason, CombatObservation observation)
    {
        List<PlayFact> facts = [];
        if (accepted)
        {
            SyncPendingCombat(_state.PendingCombat!);
            DiceRoller dice = _combatDice!;
            if (_combat!.Phase == CombatPhase.Ended)
            {
                if (CompleteCombat(dice, facts) is Definition next)
                {
                    RunChain(next, dice, facts);
                }

                DrainPendingEvents(dice, facts);
            }
        }

        return new CampaignCombatCommandResult(accepted, reason, _combat?.Observe() ?? observation, facts);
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

        if (_state.PendingCombat is not PendingCombatState pending)
        {
            throw new InvalidOperationException("No campaign combat is pending.");
        }

        string scope = pending.Continuation.RandomScope
            ?? throw new InvalidOperationException("A campaign combat continuation has no random scope.");
        _combatDice = new DiceRoller(random, _state.Seed, scope, pending.Continuation.NextRandomKey);
        (List<CombatSide> sides, _) = RestoreSides(pending);
        ProjectedBattlefield? projected = ProjectedBattlefieldFor(pending);
        _combat = CombatRunner.Restore(_rules, pending.Combat, sides, _combatDice, pending.Continuation, pending.Encounter, Setup(pending.Event), projected);
        _combat.CollectBehaviorTraces = CollectCombatBehaviorTraces;
        _combat.Domains = _state.Domains;
    }

    /// <summary>
    /// Computes the deterministic area-projected battlefield for <paramref name="pending"/> when
    /// the fight opted into <c>"layout": "from_area"</c>, or null for standard encounter layouts.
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

        Definition? area = _rules.Find(DefinitionTypes.Area, origin.AreaId, out _);
        if (area is null)
        {
            return null;
        }

        int width = fieldEl.GetProperty("width").GetInt32();
        int height = fieldEl.GetProperty("height").GetInt32();
        return AreaCombatProjector.Project(_rules, area, StructuralMap(area), origin.X, origin.Y, origin.Facing, width, height);
    }

    /// <summary>Returns an area's structural map: discovered secrets become doorways while opened doors remain doorways.</summary>
    private AreaMap StructuralMap(Definition area)
    {
        AreaMap map = Map(area);
        return map.WithEdges((x, y, facing, edge) =>
        {
            if (edge == Edge.Secret && _state.FoundSecrets.Contains(_state.EdgeKey(area, new AreaEdge(x, y, facing))))
            {
                return Edge.Door;
            }

            if (edge == Edge.Illusory && _state.FoundIllusions.Contains(_state.EdgeKey(area, new AreaEdge(x, y, facing))))
            {
                return Edge.Open;
            }

            return edge;
        });
    }

    private (List<CombatSide> Sides, List<Combatant> Members) RestoreSides(PendingCombatState pending)
    {
        List<CombatItemCopy>? sharedItems = Packs.Shared ? Combatant.SharedPackItems(_state.Inventory) : null;
        List<Combatant> party = [];
        List<Combatant> monsters = [];
        foreach (PendingCombatantSource source in pending.Participants)
        {
            Combatant member;
            if (source.PartyIndex is int partyIndex)
            {
                member = Combatant.FromCharacter(_rules, _state.Party[partyIndex], sharedItems);
            }
            else if (source.MonsterId is string monsterId)
            {
                Definition monster = _rules.Find(DefinitionTypes.Monster, monsterId, out string? problem)
                    ?? throw new RuleFailure(new ModuleDiagnostic("save.combat", problem ?? $"Unknown monster '{monsterId}'.", pending.Encounter.Module, pending.Encounter.File, "$.monsters"));
                member = Combatant.FromMonsterState(_rules, monster, source.Name);
            }
            else
            {
                throw new RuleFailure(new ModuleDiagnostic("save.combat", $"Combatant '{source.Id}' has no party or monster source.", (pending.Event ?? pending.Encounter).Module, (pending.Event ?? pending.Encounter).File, "$.combatants"));
            }

            if (member.Name != source.Name)
            {
                member = member.Renamed(source.Name);
            }

            member.Id = source.Id;
            member.Side = source.Side;
            (source.Side == 0 ? party : monsters).Add(member);
        }

        return ([new CombatSide("Party", party), new CombatSide(pending.Encounter.Name, monsters)], [.. party, .. monsters]);
    }

    /// <summary>Who is in a fight and where they start on its track, for presenting it.</summary>
    private List<FightMember> Members(Definition combat, IReadOnlyList<CombatSide> sides)
    {
        Definition track = _rules.Reference(combat, "$.track");
        Evaluator evaluator = new(_rules, null);
        List<FightMember> members = [];
        for (int side = 0; side < sides.Count; side++)
        {
            for (int index = 0; index < sides[side].Members.Count; index++)
            {
                Combatant member = sides[side].Members[index];
                Creature creature = member.Creature;
                decimal start = evaluator.TrackCurrent(creature, track);
                decimal? max = evaluator.KnownTrackMax(creature, track);
                members.Add(new FightMember(member.Name, side, creature.Monster, creature.Monster is null ? creature.Class : null, start, max, creature.Position, member.Id));
            }
        }

        return members;
    }

    private Definition? Fight(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        Definition encounter = _rules.Reference(evt, "$.encounter");
        Definition combat = evt.Json.TryGetProperty("combat", out _)
            ? _rules.Reference(evt, "$.combat")
            : _rules.OfType(DefinitionTypes.Combat).Single();
        return StartFight(evt, encounter, combat, dice, facts);
    }

    internal Definition? StartFight(Definition? evt, Definition encounter, Definition combat, DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingCombat is not null)
        {
            throw new InvalidOperationException("A campaign combat is already pending.");
        }

        long combatSequence = checked(++_state.CombatSequence);
        // Every campaign fight draws from its own keyed scope, so the same seed
        // rolls the same fight whether members are manual or automatic, and a
        // saved fight resumes without replaying the caller's command stream.
        DiceRoller combatDice = dice.Keyed(_state.Seed, CombatScope(evt ?? encounter, combatSequence));
        List<CombatItemCopy>? sharedItems = Packs.Shared ? Combatant.SharedPackItems(_state.Inventory) : null;
        List<Combatant> party = _state.Party.Select(character => Combatant.FromCharacter(_rules, character, sharedItems)).ToList();
        if (CombatRunner.FrontRowSize(combat) is not null)
        {
            // A fight with rows takes the party's from its formation: rank 0 is row 1.
            for (int index = 0; index < party.Count; index++)
            {
                if (FormationRank(_state.Party[index]) is int rank)
                {
                    party[index].ExplicitRow = rank + 1;
                }
            }
        }

        List<CombatSide> sides = Encounters.Distinct(
        [
            new CombatSide("Party", party),
            new CombatSide(encounter.Name, Encounters.Spawn(_rules, encounter, combatDice)),
        ]);
        CombatSetup? setup = Setup(evt);
        CombatAreaOrigin? areaOrigin = AreaCombatProjector.UsesAreaLayout(_state.Campaign, combat, encounter)
            ? new CombatAreaOrigin(_state.Area.QualifiedId, _state.X, _state.Y, _state.Facing)
            : null;
        ProjectedBattlefield? projected = areaOrigin is CombatAreaOrigin origin && combat.Json.TryGetProperty("field", out JsonElement fieldEl)
            ? AreaCombatProjector.Project(
                _rules,
                _state.Area,
                StructuralMap(_state.Area),
                origin.X,
                origin.Y,
                origin.Facing,
                fieldEl.GetProperty("width").GetInt32(),
                fieldEl.GetProperty("height").GetInt32())
            : null;
        _combatDice = combatDice;
        _combat = CombatRunner.Create(_rules, combat, sides, combatDice, encounter, setup, projected);
        _combat.CollectBehaviorTraces = CollectCombatBehaviorTraces;
        _combat.Domains = _state.Domains;
        ApplyDefaultControllers(_combat);
        PendingCombatState pending = new()
        {
            Event = evt,
            Encounter = encounter,
            Combat = combat,
            Continuation = _combat.Capture(),
            AreaOrigin = areaOrigin,
        };
        pending.Participants.AddRange(Sources(_combat.Sides));
        pending.Members.AddRange(Members(combat, _combat.Sides).Select(ToPendingMember));
        _state.PendingCombat = pending;

        _combat.Start(CombatRunner.RoundLimit(combat));
        SyncPendingCombat(pending);
        return _combat.Phase == CombatPhase.Ended ? CompleteCombat(combatDice, facts) : null;
    }

    private void SyncPendingCombat(PendingCombatState pending)
    {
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
                member.Controller = side == sides[0] ? PartyCombatControl(member.Character) : CombatControlMode.Automatic;
            }
        }
    }

    private CombatControlMode PartyCombatControl(Character? character)
    {
        if (character?.CombatControlPreference is CombatControlMode preference)
        {
            return preference;
        }

        if (character?.Npc?.Json.TryGetProperty("control", out JsonElement control) == true
            && control.ValueKind == JsonValueKind.String)
        {
            return control.GetString() switch
            {
                "automatic" => CombatControlMode.Automatic,
                "manual" => CombatControlMode.Manual,
                _ => DefaultCombatControl,
            };
        }

        return DefaultCombatControl;
    }

    private List<PendingCombatantSource> Sources(IReadOnlyList<CombatSide> sides)
    {
        List<PendingCombatantSource> sources = [];
        for (int side = 0; side < sides.Count; side++)
        {
            foreach (Combatant member in sides[side].Members)
            {
                int? partyIndex = member.Character is Character character
                    ? _state.Party.FindIndex(candidate => ReferenceEquals(candidate, character))
                    : null;
                sources.Add(new PendingCombatantSource(
                    member.Id,
                    side,
                    member.Name,
                    member.Creature.Monster?.QualifiedId,
                    side == 0 && partyIndex is >= 0 ? partyIndex : null));
            }
        }

        return sources;
    }

    private static PendingFightMember ToPendingMember(FightMember member) => new(
        member.Name,
        member.Side,
        member.Monster?.QualifiedId,
        member.Class?.QualifiedId,
        member.Start,
        member.Max,
        member.Position);

    private Definition? CompleteCombat(DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingCombat is not PendingCombatState pending || _combat is null)
        {
            return null;
        }

        if (pending.Finalized)
        {
            return null;
        }

        CombatResult result = _combat.Result();
        SyncParty(result.Sides[0], pending.Participants);
        bool drawFlees = result.Winner is null && pending.Event?.Json.TryGetProperty("flee_on_draw", out JsonElement draw) == true && draw.GetBoolean();
        FightOutcome outcome = result.FledSide is not null || drawFlees
            ? FightOutcome.Fled
            : result.Winner switch
            {
                0 => FightOutcome.Won,
                null => FightOutcome.Undecided,
                _ => FightOutcome.Lost,
            };
        List<FightMember> members = pending.Members
            .Select((member, index) => ToFightMember(member, index < pending.Participants.Count ? pending.Participants[index].Id : null))
            .ToList();
        facts.Add(new FightFact(pending.Encounter.Name, result.Track, members, result.Facts, outcome, result.FledSide, _combat.Observe(), pending));

        if (result.TriggerVariableChanges is { Count: > 0 } triggerVars)
        {
            foreach (CombatTriggerVariable change in triggerVars)
            {
                if (change.AreaScoped)
                {
                    _state.ValuesFor(_state.Area)[change.VariableId] = change.Value;
                }
                else
                {
                    _state.Variables[change.VariableId] = change.Value;
                }

                facts.Add(new VariableFact(change.VariableId, change.Value));
            }
        }

        decimal earned = result.Sides.Count > 1
            ? result.Sides[1].Members.Where(member => member.Defeated && !member.Escaped && member.Creature.Monster is not null)
                .Sum(member => member.Creature.Monster!.Json.GetProperty("xp").GetDecimal())
            : 0;
        if (earned > 0)
        {
            Award(pending.Event ?? pending.Encounter, pending.Event is null ? "$" : "$.encounter", earned, false, result.Sides[0].Members.Select(member => !member.Defeated).ToList(), dice, facts);
        }

        if (outcome == FightOutcome.Won)
        {
            List<Definition> lootTables = [];
            if (pending.Encounter.Json.TryGetProperty("loot_table", out _))
            {
                lootTables.Add(_rules.Reference(pending.Encounter, "$.loot_table"));
            }

            if (result.Sides.Count > 1)
            {
                foreach (Combatant defeated in result.Sides[1].Members.Where(member => member.Defeated && !member.Escaped && member.Creature.Monster is not null))
                {
                    Definition monster = defeated.Creature.Monster!;
                    if (monster.Json.TryGetProperty("loot_table", out _))
                    {
                        lootTables.Add(_rules.Reference(monster, "$.loot_table"));
                    }
                }
            }

            bool deferLoot = pending.Event?.Json.TryGetProperty("defer_loot", out JsonElement deferEl) == true && deferEl.GetBoolean();
            if (deferLoot)
            {
                _state.PendingLootTables.AddRange(lootTables);
            }
            else if (lootTables.Count > 0)
            {
                Loot.RollLootTables(lootTables, dice, facts);
            }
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
                    next = _rules.Reference(combatEvt, $"$.ambush.{outcomeField}");
                }
            }
            else
            {
                next = outcome switch
                {
                    FightOutcome.Won => Next(combatEvt, "$.on_win"),
                    FightOutcome.Undecided => Next(combatEvt, "$.on_draw"),
                    FightOutcome.Fled => Next(combatEvt, "$.on_flee"),
                    _ => combatEvt.Json.TryGetProperty("on_lose", out _) ? Next(combatEvt, "$.on_lose") : null,
                };
            }
        }
        _state.PendingCombat = null;
        _combat = null;
        _combatDice = null;

        if (outcome != FightOutcome.Lost && result.TriggerEventIds is { Count: > 0 } triggerEventIds)
        {
            List<Definition> queued = [];
            foreach (string triggerEventId in triggerEventIds)
            {
                if (_rules.Find(DefinitionTypes.Event, triggerEventId, out _) is Definition triggerEvt)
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
                _state.PendingEvents.InsertRange(0, queued);
                DrainPendingEvents(dice, facts);
            }
        }

        if (outcome == FightOutcome.Lost && next is null)
        {
            _state.PendingLootTables.Clear();
            _state.PendingEvents.Clear();
            if (_state.Campaign.Json.TryGetProperty("wipe", out JsonElement wipe))
            {
                Definition strandedArea = _state.Area;
                int sx = _state.X;
                int sy = _state.Y;
                List<string> fallen = [];
                foreach (Character character in _state.Party)
                {
                    _state.Stranded.Add(new StrandedCharacter(character, strandedArea, sx, sy));
                    fallen.Add(character.Name);
                }

                _state.Party.Clear();
                facts.Add(new StrandedFact(strandedArea.Name, sx, sy, fallen));
                if (wipe.TryGetProperty("text", out JsonElement wipeText) && wipeText.GetString() is string narration && !string.IsNullOrWhiteSpace(narration))
                {
                    facts.Add(new TextFact(narration));
                }

                Definition hubArea = _rules.Reference(_state.Campaign, "$.wipe.area");
                string hubEntry = wipe.GetProperty("entry").GetString()!;
                ClearPresentation();
                PlaceAt(_state, hubArea, hubArea.Json.GetProperty("entries").GetProperty(hubEntry));
                SnapScheduledActors(_state.Area);
                InitializeHostileActors(_state.Area, dice);
                facts.Add(new ArrivedFact(hubArea.Name, _state.X, _state.Y, _state.Facing));
                if (wipe.TryGetProperty("event", out _))
                {
                    next = _rules.Reference(_state.Campaign, "$.wipe.event");
                }
                else
                {
                    if (CellOf(hubArea, _state.X, _state.Y) is (JsonElement cell, int cellIndex) && cell.TryGetProperty("event", out _))
                    {
                        Definition entryEvent = _rules.Reference(hubArea, $"$.cells[{cellIndex}].event");
                        RunChain(entryEvent, dice, facts);
                    }

                    if (NeedsEmptyPartyWipeFallback())
                    {
                        next = FindWipeFallbackTavern(hubArea);
                    }
                }
            }
            else
            {
                _state.Ended = true;
                facts.Add(new EndedFact("The party has fallen."));
            }
        }

        return next;
    }

    private void SyncParty(CombatSide partySide, IReadOnlyList<PendingCombatantSource> sources)
    {
        HashSet<string> syncedShared = new(StringComparer.Ordinal);
        foreach (PendingCombatantSource source in sources.Where(source => source.Side == 0 && source.PartyIndex is int))
        {
            Character character = _state.Party[source.PartyIndex!.Value];
            Combatant member = partySide.Members.Single(member => member.Id == source.Id);
            if (member.PendingLevelDelta < 0)
            {
                CharacterMutations.ApplyAlterLevel(_rules, character, member.PendingLevelDelta, out _);
            }

            foreach ((string stat, decimal delta) in member.PendingStatDeltas)
            {
                if (delta != 0 && !(_rules.TryTrack(stat, out _, out bool isMax) && isMax))
                {
                    CharacterMutations.ApplyAlterStat(_rules, character, stat, delta, out _);
                }
            }

            SyncCharacter(character, member.Creature);
            character.Prepared = member.Preparing.Count == 0 ? character.Prepared : member.Prepared.ToList();

            foreach (CombatItemCopy copy in member.Items.Where(item => item.IsEquipped).OrderByDescending(item => item.SlotIndex))
            {
                if (copy.SlotIndex < 0 || copy.SlotIndex >= character.Equipment.Count)
                {
                    continue;
                }

                if (copy.Consumed)
                {
                    character.Equipment.RemoveAt(copy.SlotIndex);
                }
                else
                {
                    character.Equipment.SetCopy(copy.SlotIndex, copy.ToItemCopy());
                }
            }

            foreach (CombatItemCopy copy in member.Items.Where(item => !item.IsEquipped && !item.IsSharedPack))
            {
                if (copy.Consumed)
                {
                    character.Pack.RemoveAt(copy.SlotIndex);
                }
                else
                {
                    character.Pack.Put(copy.SlotIndex, copy.ToItemCopy());
                }
            }

            foreach (CombatItemCopy copy in member.Items.Where(item => item.IsSharedPack))
            {
                if (!syncedShared.Add(copy.Key))
                {
                    continue;
                }

                if (copy.Consumed)
                {
                    _state.Inventory.RemoveAt(copy.SlotIndex);
                }
                else
                {
                    _state.Inventory.Put(copy.SlotIndex, copy.ToItemCopy());
                }
            }
        }
    }

    private FightMember ToFightMember(PendingFightMember member, string? id)
    {
        Definition? monster = member.MonsterId is string monsterId ? _rules.Find(DefinitionTypes.Monster, monsterId, out _) : null;
        Definition? characterClass = member.ClassId is string classId ? _rules.Find(DefinitionTypes.Class, classId, out _) : null;
        return new FightMember(member.Name, member.Side, monster, characterClass, member.Start, member.Max, member.Position, id);
    }

    private CombatSetup Setup(Definition? evt)
    {
        bool antiMagic = IsAntiMagicAtParty();
        Scope campaignScope = SceneScope();
        if (evt is null)
        {
            return new CombatSetup([], AntiMagic: antiMagic, CampaignScope: campaignScope);
        }

        List<Cell?> starts = [];
        Cell? party = Coordinate(evt, "$.party_start");
        Cell? monsters = Coordinate(evt, "$.monsters_start");
        if (party is not null || monsters is not null)
        {
            starts.Add(party);
            starts.Add(monsters);
        }

        if (!evt.Json.TryGetProperty("surprise", out JsonElement surprise))
        {
            return new CombatSetup(starts, AntiMagic: antiMagic, CampaignScope: campaignScope);
        }

        int side = surprise.GetString() == "party" ? 0 : 1;
        decimal rounds = evt.Json.TryGetProperty("surprise_rounds", out JsonElement count) ? count.GetInt32() : 1;
        return new CombatSetup(starts, side, rounds, antiMagic, campaignScope);
    }
}
