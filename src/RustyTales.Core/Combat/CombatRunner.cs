using System.Text.Json;
using System.Globalization;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>A side in a fight.</summary>
public sealed record CombatSide(string Name, IReadOnlyList<Combatant> Members);

/// <summary>How a fight ended: the facts, the winning side (null if none), the rounds fought and a side that fled (if any).</summary>
/// <param name="Track">The combat's track, which summaries show.</param>
public sealed record CombatResult(
    IReadOnlyList<CombatFact> Facts,
    int? Winner,
    int Rounds,
    IReadOnlyList<CombatSide> Sides,
    Definition Track,
    int? FledSide = null,
    IReadOnlyList<CombatBehaviorTrace>? BehaviorTraces = null,
    IReadOnlyList<CombatTriggerVariable>? TriggerVariableChanges = null,
    IReadOnlyList<string>? TriggerEventIds = null,
    int? SurrenderedSide = null,
    IReadOnlyList<CombatDroppedItem>? DroppedItems = null);

/// <summary>Optional encounter-specific starting positions, surprise override, anti-magic zone flag, and campaign variable scope.</summary>
public sealed record CombatSetup(
    IReadOnlyList<Cell?> Starts,
    int? SurprisedSide = null,
    decimal SurpriseRounds = 1,
    bool AntiMagic = false,
    Scope? CampaignScope = null,
    bool AllowSurrender = false,
    IReadOnlyDictionary<string, Cell>? CombatantStarts = null,
    bool AllowDisengage = false);

/// <summary>
/// The fixed combat loop. Each round: initiative (every round or once, as the
/// combat definition says), then each creature's turn: start-of-turn condition
/// operations, then actions while its budget lasts, then its timed conditions
/// count down. The combat definition supplies the formulas and budget; actions
/// and operations supply what happens. Choices are a simple deterministic
/// policy: the first use in a creature's list it can afford and that has a
/// target, or the highest-scoring one where its uses are scored.
/// </summary>
/// <exception cref="RuleFailure">A rule expression failed during the fight.</exception>
public sealed partial class CombatRunner
{
    private readonly RuleSet _rules;
    private readonly Definition _combat;
    private readonly Definition? _encounter;
    private readonly Evaluator _evaluator;
    private readonly Evaluator _previewEvaluator;
    private readonly DiceRoller _dice;
    private readonly List<CombatSide> _sides;
    private readonly CombatSetup? _setup;
    private int? _fledSide;
    private Combatant? _lastActor;
    private readonly List<CombatFact> _facts = [];
    private readonly Definition _track;
    private readonly CombatField? _field;
    private readonly bool _inPlace;
    private readonly Cell? _worldOrigin;
    private readonly float _cellSize;
    private readonly HashSet<int> _firedTriggers = [];
    private readonly List<Cell> _openedCells = [];
    private readonly List<CombatTriggerVariable> _triggerVariableChanges = [];
    private readonly List<string> _triggerEventIds = [];
    private readonly List<CombatDroppedItem> _droppedItems = [];
    private Combatant? _turn;
    private bool _combatInitialized;
    private Definition? _activeSpell;
    private int _activeSpellPower = 1;
    private int _activeSpellMaxPower = 1;

    private CombatRunner(RuleSet rules, Definition combat, IReadOnlyList<CombatSide> sides, DiceRoller dice, Definition? encounter, CombatSetup? setup, bool initialize, ProjectedBattlefield? projected = null)
    {
        _rules = rules;
        _combat = combat;
        _encounter = encounter;
        _dice = dice;
        _setup = setup;
        _evaluator = new Evaluator(rules, dice);
        _previewEvaluator = new Evaluator(rules, null);
        _track = rules.Reference(combat, "$.track");
        _sides = sides.ToList();
        _inPlace = projected?.InPlace == true;
        _worldOrigin = _inPlace ? new Cell(projected!.WorldOriginX, projected.WorldOriginY) : null;
        _cellSize = _inPlace && projected!.CellSize > 0f ? projected.CellSize : 1f;
        _field = CombatField.Of(
            rules,
            combat,
            encounter,
            projected?.Terrain,
            projected?.Tilemap,
            projected?.BlockedEdges,
            projected?.FloorHeights,
            projected?.VerticalLinks,
            projected?.CanSee3D);
        AssignStableIds();
        if (initialize)
        {
            InitializeMembers();
        }
        else
        {
            EnsureCommonActions();
        }

        InitializeBehaviorController();
    }

    private void InitializeMembers()
    {
        HashSet<Cell> occupied = [];
        IReadOnlyDictionary<string, Cell>? explicitStarts = _setup?.CombatantStarts;

        // First pass: initialize tracks/uses/sides and reserve explicit per-combatant live world cells (in-place combat).
        if (_field is not null && explicitStarts is { Count: > 0 })
        {
            for (int side = 0; side < _sides.Count; side++)
            {
                for (int index = 0; index < _sides[side].Members.Count; index++)
                {
                    Combatant member = _sides[side].Members[index];
                    StartCombatTracks(member);
                    member.RefreshUsesAndReactions(_rules, _combat);
                    member.Side = side;
                    if (!string.IsNullOrEmpty(member.Id) && explicitStarts.TryGetValue(member.Id, out Cell wanted))
                    {
                        if (_field.CanOccupy(wanted, member.FootprintWidth, member.FootprintHeight, _field.Zones ? null : occupied))
                        {
                            member.Creature.Position = wanted;
                            if (!_field.Zones)
                            {
                                foreach (Cell occ in member.OccupiedCells(wanted))
                                {
                                    occupied.Add(occ);
                                }
                            }
                        }
                        else
                        {
                            member.Creature.Position = _field.Deploy(side, 1, wanted, occupied, member.FootprintWidth, member.FootprintHeight)[0];
                        }
                    }
                }
            }

            // Second pass: deploy any remaining members (party followers or freshly spawned encounter enemies) near their side anchor.
            for (int side = 0; side < _sides.Count; side++)
            {
                List<Combatant> unplaced = _sides[side].Members
                    .Where(member => member.Creature.Position is null)
                    .ToList();
                if (unplaced.Count == 0)
                {
                    continue;
                }

                Cell? anchor = _setup is not null && _setup.Starts.Count > side ? _setup.Starts[side] : null;
                foreach (Combatant member in unplaced)
                {
                    member.Creature.Position = _field.Deploy(side, 1, anchor, occupied, member.FootprintWidth, member.FootprintHeight)[0];
                }
            }

            LayOutBoards();
            return;
        }

        for (int side = 0; side < _sides.Count; side++)
        {
            Cell? anchor = _setup is not null && _setup.Starts.Count > side ? _setup.Starts[side] : null;
            for (int index = 0; index < _sides[side].Members.Count; index++)
            {
                Combatant member = _sides[side].Members[index];
                StartCombatTracks(member);
                member.RefreshUsesAndReactions(_rules, _combat);
                member.Side = side;
                member.Creature.Position = _field?.Deploy(side, 1, anchor, occupied, member.FootprintWidth, member.FootprintHeight)[0];
            }
        }

        LayOutBoards();
    }

    /// <summary>
    /// How many stand to a line on a side's board laid out from a count, when the combat puts
    /// its sides on boards (board_width); null for a fight without boards.
    /// </summary>
    public static int? BoardWidth(Definition combat) =>
        combat.Json.TryGetProperty("board_width", out JsonElement width) ? width.GetInt32() : null;

    /// <summary>
    /// Puts each side on its board, in a fight whose combat sets a board width. A member that
    /// already has a place (a party member, from the campaign's formation) keeps it; the rest
    /// stand in lines of the board width, front line first, in the order the side lists them:
    /// a member an encounter, partner or summon names a row for goes on that line, and each
    /// further group of characters starts a line of its own. Without boards everyone is on row 1.
    /// </summary>
    private void LayOutBoards()
    {
        int? width = BoardWidth(_combat);
        foreach (CombatSide side in _sides)
        {
            if (width is not int lineWidth)
            {
                foreach (Combatant member in side.Members)
                {
                    member.Row = member.ExplicitRow ?? 1;
                }

                continue;
            }

            int line = 0;
            int filled = 0;
            int? lastGroup = null;
            foreach (Combatant member in side.Members.Where(member => member.Board is null))
            {
                if (member.ExplicitRow is int row)
                {
                    member.Board = (NextFree(side, row - 1), row - 1);
                    continue;
                }

                if (lastGroup is int group && group != member.Group && filled > 0)
                {
                    line++;
                    filled = 0;
                }

                if (filled == lineWidth)
                {
                    line++;
                    filled = 0;
                }

                member.Board = (NextFree(side, line), line);
                filled++;
                lastGroup = member.Group;
            }

            if (side.Members.Count == 0)
            {
                continue;
            }

            int front = side.Members.Min(member => member.Board!.Value.Y);
            foreach (Combatant member in side.Members)
            {
                member.Row = member.ExplicitRow ?? member.Board!.Value.Y - front + 1;
            }
        }

        UpdateDepths();
    }

    /// <summary>The next free x on line <paramref name="y"/> of <paramref name="side"/>'s board: one past the last taken, or 0.</summary>
    private static int NextFree(CombatSide side, int y)
    {
        List<int> taken = side.Members.Where(member => member.Board is (_, int at) && at == y).Select(member => member.Board!.Value.X).ToList();
        return taken.Count == 0 ? 0 : taken.Max() + 1;
    }

    /// <summary>
    /// Works out every combatant's depth: how many of its side still in the fight stand straight
    /// ahead of it on its side's board (<see cref="BoardCast.Ahead"/>, the same line cast forward
    /// as a tactical formation's). Run whenever someone falls, leaves, returns or is summoned,
    /// so a member behind a fallen one reaches as if nobody stood there: no rule moves anybody up.
    /// </summary>
    private void UpdateDepths()
    {
        foreach (CombatSide side in _sides)
        {
            foreach (Combatant member in side.Members)
            {
                if (member.Board is not (int x, int y))
                {
                    member.Depth = 0;
                    continue;
                }

                List<(int X, int Y)> standing = side.Members
                    .Where(other => other != member && !other.Defeated && other.Board is not null)
                    .Select(other => other.Board!.Value)
                    .ToList();
                member.Depth = BoardCast.Ahead(standing, (x, y)).Count;
            }
        }
    }

    private void EnsureCommonActions()
    {
        foreach (CombatSide side in _sides)
        {
            foreach (Combatant member in side.Members)
            {
                member.RefreshUsesAndReactions(_rules, _combat);
            }
        }
    }

    /// <summary>Starts data-declared pools whose maximum depends on equipment that was added after character creation.</summary>
    private void StartCombatTracks(Combatant member)
    {
        foreach (Definition track in _rules.Tracks.Values)
        {
            if (!track.Json.TryGetProperty("start_on_combat", out _)
                || !_evaluator.Evaluate(_rules.Expression(track, "$.start_on_combat"), member.Creature, null).Boolean)
            {
                continue;
            }

            TrackValue value = member.Creature.Track(track.Id);
            if (value.Current == 0)
            {
                value.Current = _evaluator.TrackMax(member.Creature, track);
            }
        }
    }

    private decimal Distance(Creature from, Creature to) => CombatGeometry.Distance(_field, from, to);

    private bool CanSee(Creature from, Creature to) => CombatGeometry.CanSee(_field, from, to);

    private decimal AlliesNear(Creature creature, Creature target) => CombatGeometry.AlliesNear(_field, OwnerOf(creature), target, Everyone);

    private decimal Nearest(Creature creature) => CombatGeometry.Nearest(_field, OwnerOf(creature), creature, Everyone);

    /// <summary>The combatant a creature (or its preview copy) belongs to.</summary>
    private Combatant? OwnerOf(Creature creature)
    {
        return Everyone.FirstOrDefault(member => member.Creature == creature) ?? _previewOwners.GetValueOrDefault(creature);
    }

    /// <summary>
    /// Whether <paramref name="use"/> could target <paramref name="targetId"/>
    /// if <paramref name="actor"/> stood on <paramref name="endpoint"/>: the
    /// same legality the actor's next decision would offer from there.
    /// </summary>
    internal bool LegalFrom(Combatant actor, UseOption use, string targetId, Cell endpoint)
    {
        Cell? position = actor.Creature.Position;
        actor.Creature.Position = endpoint;
        try
        {
            return Options(actor, preview: true, allCandidates: true)
                .Any(option => ReferenceEquals(option.Use, use) && option.Targets.Any(target => target.Id == targetId));
        }
        finally
        {
            actor.Creature.Position = position;
        }
    }

    /// <summary>Rounds a fight runs when its combat definition sets no round_limit.</summary>
    public const int DefaultRoundLimit = 100;

    /// <summary>The combat definition's round_limit, or the default.</summary>
    public static int RoundLimit(Definition combat)
    {
        return combat.Json.TryGetProperty("round_limit", out JsonElement limit) ? limit.GetInt32() : DefaultRoundLimit;
    }

    /// <summary>Fights the sides under the combat definition, on the encounter's terrain when it has some.</summary>
    public static CombatResult Run(
        RuleSet rules,
        Definition combat,
        IReadOnlyList<CombatSide> sides,
        DiceRoller dice,
        int maxRounds,
        Definition? encounter = null,
        CombatSetup? setup = null,
        bool collectBehaviorTraces = false,
        ProjectedBattlefield? projected = null)
    {
        CombatRunner runner = new(rules, combat, sides, dice, encounter, setup, initialize: true, projected)
        {
            CollectBehaviorTraces = collectBehaviorTraces,
        };
        return runner.Fight(maxRounds);
    }

    /// <summary>Creates a live owner. Call <see cref="Start(int)"/> to begin rolling and advancing it.</summary>
    public static CombatRunner Create(RuleSet rules, Definition combat, IReadOnlyList<CombatSide> sides, DiceRoller dice, Definition? encounter = null, CombatSetup? setup = null, ProjectedBattlefield? projected = null)
    {
        return new CombatRunner(rules, combat, sides, dice, encounter, setup, initialize: true, projected);
    }

    /// <summary>Everyone in the fight, on every side.</summary>
    internal IEnumerable<Combatant> Fighters => Everyone;

    private IEnumerable<Combatant> Everyone => _sides.SelectMany(side => side.Members);

    private CombatResult Fight(int maxRounds)
    {
        return RunAllAutomatic(maxRounds);

    }

    private bool ElectiveInitiative => _combat.Json.TryGetProperty("initiative_mode", out JsonElement mode) && mode.GetString() == "elective";

    private Combatant? NextElective(Combatant? last, HashSet<Combatant> tookTurns)
    {
        List<Combatant> candidates = Everyone.Where(member => !member.Defeated && !tookTurns.Contains(member)).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        OfferInitiative(last, candidates);
        if (last is null || last.Defeated || !_combat.Json.TryGetProperty("initiative_score", out _))
        {
            return candidates[0];
        }

        int before = _dice.Rolls.Count;
        (Combatant Member, decimal Score, int Index) best = candidates
            .Select((member, index) => (Member: member, Score: Number(_combat, "$.initiative_score", new Scope(last.Creature, member.Creature)), Index: index))
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Index)
            .First();
        Record(new InitiativeChoiceFact(last.DisplayName, best.Member.DisplayName, best.Score), before, last, [best.Member]);
        return best.Member;
    }

    /// <summary>
    /// Rolls surprise at the start. By side, once per side with self as the
    /// side's lead (the member surprise_lead ranks highest, else the first)
    /// and target as the next side's lead. By creature, each creature against
    /// each enemy, losing the most rounds any enemy gives it, so only some may
    /// be surprised.
    /// </summary>
    private void RollSurprise()
    {
        if (_setup?.SurprisedSide is int forced)
        {
            if (forced < 0 || forced >= _sides.Count || _setup.SurpriseRounds <= 0)
            {
                return;
            }

            CombatSide side = _sides[forced];
            foreach (Combatant member in side.Members)
            {
                member.SurprisedRounds = _setup.SurpriseRounds;
            }

            Record(new SurprisedFact(side.Name, _setup.SurpriseRounds));
            return;
        }

        if (!_combat.Json.TryGetProperty("surprise", out _))
        {
            return;
        }

        bool byCreature = _combat.Json.TryGetProperty("surprise_by", out JsonElement by) && by.GetString() == "creature";
        if (byCreature)
        {
            foreach (Combatant member in Everyone)
            {
                int before = _dice.Rolls.Count;
                decimal rounds = Everyone.Where(enemy => enemy.Side != member.Side)
                    .Select(enemy => Number(_combat, "$.surprise", new Scope(member.Creature, enemy.Creature)))
                    .DefaultIfEmpty(0)
                    .Max();
                if (rounds > 0)
                {
                    member.SurprisedRounds = rounds;
                    Record(new SurprisedFact(member.DisplayName, rounds), before);
                }
            }

            return;
        }

        for (int index = 0; index < _sides.Count; index++)
        {
            CombatSide side = _sides[index];
            int before = _dice.Rolls.Count;
            Combatant? lead = Lead(side);
            Combatant? other = _sides.Count > 1 ? Lead(_sides[(index + 1) % _sides.Count]) : null;
            decimal rounds = Number(_combat, "$.surprise", new Scope(lead?.Creature, other?.Creature));
            if (rounds > 0)
            {
                foreach (Combatant member in side.Members)
                {
                    member.SurprisedRounds = rounds;
                }

                Record(new SurprisedFact(side.Name, rounds), before);
            }
        }
    }

    /// <summary>The member of a side that surprise_lead ranks highest (the first on a tie), or its first member.</summary>
    private Combatant? Lead(CombatSide side)
    {
        if (side.Members.Count == 0 || !_combat.Json.TryGetProperty("surprise_lead", out _))
        {
            return side.Members.FirstOrDefault();
        }

        return side.Members.OrderByDescending(member => Number(_combat, "$.surprise_lead", new Scope(member.Creature, null))).First();
    }

    /// <summary>
    /// Everyone still fighting, in initiative order. Creatures who fall later
    /// keep their place and are skipped; with initiative each round, the next
    /// roll drops them.
    /// </summary>
    private List<Combatant> TurnOrder()
    {
        _roundInitiatives.Clear();
        bool highestFirst = _combat.Json.GetProperty("initiative_order").GetString() == "highest-first";
        List<(decimal Value, int Index, List<Combatant> Group)> groups = [];
        if (_combat.Json.GetProperty("initiative_by").GetString() == "side")
        {
            for (int side = 0; side < _sides.Count; side++)
            {
                List<Combatant> standing = _sides[side].Members.Where(member => !member.Defeated).ToList();
                if (standing.Count > 0)
                {
                    decimal initVal = RollInitiative(standing[0], _sides[side].Name);
                    foreach (Combatant m in standing)
                    {
                        _roundInitiatives[m.Id] = initVal;
                    }

                    groups.Add((initVal, side, standing));
                }
            }
        }
        else
        {
            int index = 0;
            foreach (Combatant combatant in Everyone.Where(member => !member.Defeated))
            {
                decimal initVal = RollInitiative(combatant, combatant.DisplayName, combatant);
                _roundInitiatives[combatant.Id] = initVal;
                groups.Add((initVal, index, [combatant]));
                index++;
            }
        }

        IEnumerable<(decimal Value, int Index, List<Combatant> Group)> ordered = highestFirst
            ? groups.OrderByDescending(group => group.Value).ThenBy(group => group.Index)
            : groups.OrderBy(group => group.Value).ThenBy(group => group.Index);
        return ordered.SelectMany(group => group.Group).ToList();
    }

    private decimal RollInitiative(Combatant self, string who, Combatant? subject = null)
    {
        int before = _dice.Rolls.Count;
        decimal value = Number(_combat, "$.initiative", new Scope(self.Creature, null));
        subject ??= Everyone.FirstOrDefault(member => member.Name == who || member.DisplayName == who);
        Record(new InitiativeFact(who, value), before, subject);
        return value;
    }

    /// <summary>Fills a creature's budgets to their per_turn amounts.</summary>
    private void Refill(Combatant actor)
    {
        int index = 0;
        foreach (JsonElement entry in _combat.Json.GetProperty("budget").EnumerateArray())
        {
            decimal perTurn = Number(_combat, $"$.budget[{index}].per_turn", new Scope(actor.Creature, null));
            actor.Budget[entry.GetProperty("id").GetString()!] = (int)Math.Clamp(decimal.Floor(perTurn), 0, int.MaxValue);
            index++;
        }
    }

    /// <summary>Whether self.rolled counts checks over the whole round (the combat's rolled: "round") rather than since the creature's own turn began.</summary>
    private bool RolledByRound => _combat.Json.TryGetProperty("rolled", out JsonElement rolled) && rolled.GetString() == "round";

    /// <summary>Whether defeated creatures still run their conditions and count them down (the combat's downed_conditions).</summary>
    private bool DownedConditions => _combat.Json.TryGetProperty("downed_conditions", out JsonElement downed) && downed.GetBoolean();

    /// <summary>
    /// A defeated creature's turn when downed_conditions is on, at its place
    /// in the order (or at the round's end if it has none): its
    /// conditions' start-of-turn operations, then their end-of-turn ones and
    /// durations, but no actions (bleeding out, a save to stabilise).
    /// </summary>
    private void DownedTurn(Combatant downed)
    {
        _turn = downed;
        CountDown(downed, atStart: true);
        RunTurnBoundary(CombatBoundary.TurnStart, downed, downed: true);
        EndTurn(downed, downed: true);
        _turn = null;
    }

    /// <summary>
    /// Durations count down at the end of the holder's own turn, so a
    /// condition lasting 1 round always covers the holder's next turn,
    /// whatever the initiative order (unless its rounds_end is turn_start:
    /// those count down as the holder's turn begins).
    /// </summary>
    private void EndTurn(Combatant combatant, bool downed = false)
    {
        if (combatant.SurprisedRounds > 0)
        {
            combatant.SurprisedRounds--;
        }

        RunTurnBoundary(CombatBoundary.TurnEnd, combatant, downed);
        CompleteTurnEnd(combatant);
    }

    private void CompleteTurnEnd(Combatant combatant)
    {
        CountDown(combatant, atStart: false);
        TickSideSwitchAtTurnEnd(combatant);
        TickTransformAtTurnEnd(combatant);
        TickTimeStopAtTurnEnd(combatant);
        combatant.AppliedThisTurn.Clear();
        CheckDefeated(combatant);
        ClearTimeStopIfCasterDefeated();
    }

    /// <summary>
    /// Counts down the creature's timed conditions that end at this point of
    /// its turn (a condition's rounds_end), removing those that run out. At
    /// the end of a turn, one applied during it isn't counted yet.
    /// </summary>
    private void CountDown(Combatant combatant, bool atStart)
    {
        foreach (Conditions.ActiveCondition entry in combatant.ActiveConditions.Entries.ToList())
        {
            if (entry.TurnsLeft is not decimal turns)
            {
                continue;
            }

            Definition condition = entry.Condition;
            bool endsAtStart = condition.Json.TryGetProperty("rounds_end", out JsonElement end) && end.GetString() == "turn_start";
            if (endsAtStart != atStart || (!atStart && combatant.AppliedThisTurn.Contains(condition)))
            {
                continue;
            }

            if (turns > 1)
            {
                entry.TurnsLeft = turns - 1;
                continue;
            }

            combatant.ActiveConditions.Remove(condition);
            Record(new ConditionFact(combatant.DisplayName, condition.Name, false, null, condition), subject: combatant);
        }
    }

    /// <summary>
    /// The use a creature takes next: the first in its list it can afford,
    /// that is available and has a target. When any of its uses has a score,
    /// every such option is scored against its target (a use without one
    /// scores 0) and the highest is taken, the first on a tie.
    /// </summary>
    private (UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)? Choose(
        Combatant actor,
        IReadOnlyList<UseOption>? excluded = null)
    {
        bool scored = actor.Uses.Any(use => use.Action.Json.TryGetProperty("score", out _));
        (UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)? best = null;
        decimal bestScore = 0;
        foreach ((UseOption use, List<Combatant> targets, IReadOnlyDictionary<string, decimal>? spellCosts, int? portionCount) in Options(actor, excluded: excluded))
        {
            if (!scored)
            {
                return (use, targets, spellCosts, portionCount);
            }

            decimal score = use.Action.Json.TryGetProperty("score", out _)
                ? Number(use.Action, "$.score", new Scope(actor.Creature, targets[0].Creature, use.Parameters, Item: use.ItemCopy))
                : 0;
            if (best is null || score > bestScore)
            {
                best = (use, targets, spellCosts, portionCount);
                bestScore = score;
            }
        }

        return best;
    }

    /// <summary>The uses a creature could take now, in its list's order, each with its targets.</summary>
    private IEnumerable<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> Options(
        Combatant actor,
        bool preview = false,
        bool allCandidates = false,
        IReadOnlyList<UseOption>? excluded = null)
    {
        if (_hookContext is null || !_rules.Domains.HasHookHandlers(Sdk.RpgHooks.CombatLegalActions, _rules.Scripts))
        {
            return EnumerateOptions(actor, preview, allCandidates, excluded);
        }

        // Inspect candidate targets with preview: true so combat.legal_actions never consumes
        // random rolls (for example prefer: "1d6") on uses that are filtered out or unselected (R12004-7).
        List<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> candidates =
            EnumerateOptions(actor, preview: true, allCandidates: allCandidates || !preview, excluded).ToList();
        List<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> filtered =
            FilterLegalActionsWithHook(actor, candidates);
        if (preview || allCandidates)
        {
            return filtered;
        }

        return ResolveFilteredTargets(actor, filtered);
    }

    private IEnumerable<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> ResolveFilteredTargets(
        Combatant actor,
        List<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> filtered)
    {
        foreach ((UseOption use, _, IReadOnlyDictionary<string, decimal>? spellCosts, int? portionCount) in filtered)
        {
            List<Combatant> targets;
            try
            {
                targets = Targets(actor, use, preview: false, allCandidates: false);
            }
            catch (RuleFailure)
            {
                continue;
            }

            if (targets.Count > 0 && actor.Controller == CombatControlMode.Automatic && IsNonEscapeSingleMoveAction(use.Action))
            {
                targets = targets.Where(target => CanTakeAutomaticMoveStep(actor, use, target)).ToList();
            }

            if (targets.Count > 0)
            {
                yield return (use, targets, spellCosts, portionCount);
            }
        }
    }

    private IEnumerable<(UseOption Use, List<Combatant> Targets, IReadOnlyDictionary<string, decimal>? SpellCosts, int? PortionCount)> EnumerateOptions(
        Combatant actor,
        bool preview = false,
        bool allCandidates = false,
        IReadOnlyList<UseOption>? excluded = null)
    {
        foreach (UseOption use in actor.Uses)
        {
            if (excluded is not null && excluded.Any(candidate => ReferenceEquals(candidate, use)))
            {
                continue;
            }

            if (!Affordable(actor, use.Action))
            {
                continue;
            }

            bool available = true;
            if (use.Action.Json.TryGetProperty("available", out _))
            {
                try
                {
                    available = PreviewBoolean(use.Action, "$.available", new Scope(actor.Creature, null, use.Parameters, Item: use.ItemCopy)) is true;
                }
                catch (RuleFailure)
                {
                    continue;
                }
            }

            if (!available)
            {
                continue;
            }

            List<Combatant> targets;
            try
            {
                targets = Targets(actor, use, preview, allCandidates);
            }
            catch (RuleFailure)
            {
                continue;
            }

            if (targets.Count == 0 && !(preview && _field is not null && HasAreaShape(use)))
            {
                continue;
            }

            if (!preview && !allCandidates && actor.Controller == CombatControlMode.Automatic && IsNonEscapeSingleMoveAction(use.Action))
            {
                targets = targets.Where(target => CanTakeAutomaticMoveStep(actor, use, target)).ToList();
                if (targets.Count == 0)
                {
                    continue;
                }
            }

            if (!actor.CanUseAmmo(_rules, use))
            {
                continue;
            }

            int? portionCount = null;
            if (use.Action.Json.TryGetProperty("portions", out _))
            {
                portionCount = PreviewPortionCount(actor, use);
                if (portionCount is null || portionCount <= 0)
                {
                    continue;
                }
            }

            if (use.Action.Json.TryGetProperty("swings", out _)
                || ItemProperties.ResolveAmmoSpec(_rules, use.Item ?? use.ItemCopy?.Item, use.Action)?.ShotsPath is not null)
            {
                int? swingCount = PreviewSwingCount(actor, use, targets.FirstOrDefault());
                if (swingCount is null || swingCount <= 0)
                {
                    continue;
                }
            }

            IReadOnlyDictionary<string, decimal>? spellCosts = null;
            bool spellUnavailable = !actor.CanUseItem(use);
            if (!spellUnavailable && use.DeviceSpell is Definition deviceSpell)
            {
                if (_setup?.AntiMagic == true
                    || !CanKnowDeviceSpell(actor, use)
                    || (!use.DeviceIgnoreCosts && !actor.CanCast(deviceSpell)))
                {
                    spellUnavailable = true;
                }
            }

            if (!spellUnavailable && use.Spell is Definition knownSpell)
            {
                spellUnavailable = (_setup?.AntiMagic == true) || !actor.CanCast(knownSpell);
            }

            if (!spellUnavailable && PricedSpellOf(use) is Definition spell && !actor.CastsLeft.ContainsKey(spell))
            {
                try
                {
                    // Candidate inspection must not consume the shared random stream.
                    // Variable-power spells/devices stay offered as long as their minimum power
                    // is affordable (so players can cast at a lower power when default
                    // power exceeds remaining resources). Default-power deterministic
                    // costs are previewed for UI display.
                    RustyTales.Core.Domains.SpellPowerBounds bounds = ResolveUsePowerBounds(actor, use, null);
                    IReadOnlyDictionary<string, decimal>? minTrackCosts = PreviewSpellCostValuesAt(actor, spell, bounds.Min, bounds.Max);
                    IReadOnlyDictionary<string, decimal>? minPoolCosts = RustyTales.Core.Domains.SpellPower.TryPreviewPoolCosts(_rules, actor.Creature, spell, bounds.Min, bounds.Max);
                    if (minTrackCosts is not null && minPoolCosts is not null)
                    {
                        spellUnavailable = !SpellAffordableAt(
                            actor,
                            spell,
                            bounds.Min,
                            bounds.Max,
                            minTrackCosts,
                            minPoolCosts,
                            ignoreKnown: use.DeviceSpell is not null && use.DeviceIgnoreKnown);
                    }

                    if (!spellUnavailable)
                    {
                        spellCosts = PreviewSpellCostValuesAt(actor, spell, bounds.Default, bounds.Max);
                    }
                }
                catch (RuleFailure)
                {
                    continue;
                }
            }

            if (!spellUnavailable)
            {
                yield return (use, targets, spellCosts, portionCount);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="actor"/>, choosing for itself, leaves <paramref name="other"/> on another side alone: it has
    /// an attitude of its own to them that isn't hostile. A player's fighter attacks whom the player says.
    /// </summary>
    private bool Spares(Combatant actor, Combatant other) =>
        actor.Controller == CombatControlMode.Automatic
        && Attitudes.Personal(
            actor.Character,
            other.Character,
            World.InParty(other.Character),
            other.Character.Faction ?? (World.InParty(other.Character) ? Attitudes.PartyFaction : null)) is Attitude.Neutral or Attitude.Friendly;

    /// <summary>
    /// Who a use would target now: the candidates of the action's target kind
    /// that its valid_target accepts, then for a single target the one its
    /// prefer ranks highest (the first on a tie), or without prefer the enemy
    /// with the least left, the first ally, the ally missing the most, or the
    /// first fallen ally.
    /// </summary>
    private List<Combatant> Targets(Combatant actor, UseOption use, bool preview = false, bool allCandidates = false)
    {
        Definition action = use.Action;
        string kind = action.Json.GetProperty("target").GetString()!;
        List<Combatant> enemies = Everyone.Where(member => !IsFalling(member) && member.Side != actor.Side && !Spares(actor, member)).ToList();
        List<Combatant> allies = Everyone.Where(member => !member.Defeated && member.Side == actor.Side).ToList();
        List<Combatant> candidates = kind switch
        {
            "self" => [actor],
            "enemy" or "all_enemies" or "enemy_group" => enemies,
            "ally" or "all_allies" or "ally_group" => allies,
            "fallen_ally" => Everyone.Where(member => member.Defeated && !member.Escaped && member.Side == actor.Side && member != actor).ToList(),
            _ => allies.Where(member => preview ? PreviewMissing(member) > 0 : Missing(member) > 0).ToList(),
        };
        // A range is how far it reaches and needs line of sight; without one, it reaches anyone (moving toward an enemy out of sight).
        if (_field is not null && kind != "self" && action.Json.TryGetProperty("range", out _))
        {
            decimal? range = PreviewNumber(action, "$.range", new Scope(actor.Creature, null, use.Parameters, Item: use.ItemCopy));
            if (range is not decimal knownRange)
            {
                return [];
            }

            candidates = candidates.Where(candidate => Distance(actor.Creature, candidate.Creature) <= knownRange && CanSee(actor.Creature, candidate.Creature)).ToList();
        }

        if (action.Json.TryGetProperty("valid_target", out _))
        {
            candidates = candidates.Where(candidate =>
                PreviewBoolean(action, "$.valid_target", new Scope(actor.Creature, candidate.Creature, use.Parameters, Item: use.ItemCopy)) is true).ToList();
        }

        // A blow cast through the boards can't pass a member of the actor's own side still in the fight.
        if (Casts(action))
        {
            candidates = candidates.Where(candidate => candidate.Side == actor.Side || !BlockedByOwnSide(actor, candidate)).ToList();
        }

        if (preview || allCandidates)
        {
            return candidates;
        }

        // A capped action still needs the complete legal candidate set before
        // Act evaluates its committed cap or target budget. Reducing an ordinary
        // enemy/ally action to one here would make automatic max_targets or
        // target_budget actions silently affect one target even when the
        // authored cap or budget is larger.
        if (kind is "self" or "all_enemies" or "all_allies" || HasTargetCap(action) || candidates.Count == 0)
        {
            return candidates;
        }

        if (kind is "enemy_group" or "ally_group")
        {
            return PickAutomaticGroup(actor, use, candidates);
        }

        if (action.Json.TryGetProperty("prefer", out _))
        {
            // Highest first; OrderByDescending is stable, so ties keep listing order.
            return [candidates.OrderByDescending(candidate => Number(action, "$.prefer", new Scope(actor.Creature, candidate.Creature, use.Parameters, Item: use.ItemCopy))).First()];
        }

        return kind switch
        {
            "enemy" => [candidates.OrderBy(Left).First()],
            "hurt_ally" => [candidates.OrderByDescending(Missing).First()],
            _ => [candidates[0]],
        };
    }

    private List<Combatant> PickAutomaticGroup(Combatant actor, UseOption use, List<Combatant> candidates)
    {
        Definition action = use.Action;
        List<IGrouping<int, Combatant>> groups = candidates.GroupBy(candidate => candidate.Group).OrderBy(g => g.Key).ToList();
        if (groups.Count <= 1)
        {
            return candidates;
        }

        if (action.Json.TryGetProperty("prefer", out _))
        {
            return groups
                .OrderByDescending(group => group.Sum(candidate => Number(action, "$.prefer", new Scope(actor.Creature, candidate.Creature, use.Parameters, Item: use.ItemCopy))))
                .ThenBy(group => group.Key)
                .First()
                .ToList();
        }

        return groups
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Min(Left))
            .ThenBy(group => group.Key)
            .First()
            .ToList();
    }

    /// <summary>What a creature has left on the combat's track.</summary>
    private decimal Left(Combatant combatant) => combatant.Creature.Track(_track.Id).Current ?? 0;

    /// <summary>How far below its maximum a creature is on the combat's track.</summary>
    private decimal Missing(Combatant combatant)
    {
        return Located(_track, "$", () => _evaluator.TrackMax(combatant.Creature, _track)) - Left(combatant);
    }

    private void Act(
        Combatant actor,
        UseOption use,
        List<Combatant> targets,
        IReadOnlyList<Combatant>? selectedTargets = null,
        int? committedMaxTargets = null,
        int? rollsBefore = null,
        bool alreadyPaid = false,
        IReadOnlyList<DiceRoll>? committedRolls = null,
        int? committedPortions = null,
        IReadOnlyDictionary<string, decimal>? committedSpellCosts = null,
        IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts = null,
        IReadOnlyList<Cell>? path = null,
        bool itemAlreadyPaid = false,
        decimal? committedTargetBudget = null,
        bool preserveTargetOrder = true)
    {
        Definition action = use.Action;
        if (selectedTargets is not null)
        {
            targets = selectedTargets.ToList();
        }

        Definition? itemDef = use.Item
            ?? use.FromItemDef
            ?? (use.FromItem is string fromKind
                ? actor.Creature.Equipment.FirstOrDefault(item => item.Json.TryGetProperty("kind", out JsonElement kindEl) && kindEl.GetString() == fromKind)
                : null);
        if (committedMaxTargets is not null || committedTargetBudget is not null)
        {
            int before = rollsBefore ?? _dice.Rolls.Count;
            bool keepOrder = selectedTargets is not null && preserveTargetOrder;
            targets = SelectCommittedTargets(actor, use, targets, committedMaxTargets, committedTargetBudget, keepOrder);
            string targetDesc = targets.Count > 0 ? string.Join(", ", targets.Select(target => target.DisplayName)) : "nobody";
            Record(new ActionFact(actor.DisplayName, use.Name, targetDesc, use.Action, use.Spell, itemDef), before, actor, targets, committedRolls);
        }
        else
        {
            string targetDesc = targets.Count > 0 ? string.Join(", ", targets.Select(target => target.DisplayName)) : "nobody";
            Record(new ActionFact(actor.DisplayName, use.Name, targetDesc, use.Action, use.Spell, itemDef), subject: actor, targets: targets);
        }

        bool isItemUse = use.Item is not null;
        bool isReaction = _interrupted.Count > 0;
        Definition? effectiveSpell = use.Spell ?? use.DeviceSpell;

        if (AskCombatOrderHook("commit", actor, use.Action.QualifiedId, use.Name, targets.Select(t => t.Id).ToList()))
        {
            return;
        }

        // Ask item.use hook BEFORE default item consumption so a hook can roll checks,
        // update live combat copy count/charges via q.place, and own custom success/failure
        // costs without default PayItemUse pre-spending the copy (R12010-1 & R12010-12).
        // When itemAlreadyPaid is true (delayed cast landing), item.use was already queried
        // at commitment before the charge was spent (#13370 R13370-12).
        if (!itemAlreadyPaid && AskItemUseHook(actor, use, targets))
        {
            RaiseCombatActionResolved(
                actor,
                use,
                itemDef,
                effectiveSpell,
                isItemUse: true,
                isReaction,
                targets.Select(t => t.Id).ToList(),
                succeeded: true,
                hit: true,
                outcome: "handled",
                damageDealt: 0m,
                hits: 0,
                misses: 0,
                defeatedTargets: []);
            return;
        }

        if (!alreadyPaid)
        {
            PayUse(actor, use, committedSpellCosts, committedSpellPoolCosts, payItem: !itemAlreadyPaid);
        }
        else if (!itemAlreadyPaid)
        {
            PayItemUse(actor, use);
        }

        if (effectiveSpell is Definition castSpell)
        {
            int castPower = _activeSpell == castSpell ? _activeSpellPower : 1;
            int castMaxPower = _activeSpell == castSpell ? _activeSpellMaxPower : 1;
            RustyTales.Core.Domains.SpellCastRollOutcome outcome = RustyTales.Core.Domains.SpellPower.RollOutcome(_rules, actor.Creature, castSpell, castPower, castMaxPower, _dice);
            if (!outcome.Succeeded)
            {
                Record(new CombatSpellOutcomeFact(actor.DisplayName, castSpell.Name, castPower, false, outcome.Backfired), subject: actor);
                if (outcome.Backfired
                    && castSpell.Json.TryGetProperty("power", out JsonElement powerEl)
                    && powerEl.ValueKind == JsonValueKind.Object
                    && powerEl.TryGetProperty("backfire_operations", out JsonElement backfireOps)
                    && backfireOps.ValueKind == JsonValueKind.Array)
                {
                    Scope backfireScope = new(actor.Creature, actor.Creature, Spell: castSpell, SpellPower: castPower, SpellMaxPower: castMaxPower);
                    RunOperations(castSpell, backfireOps, "$.power.backfire_operations", backfireScope, actor, actor);
                    CheckDefeated(actor);
                }
            }

            if (_hookContext is not null)
            {
                List<RustyTales.Kernel.Facts.PlayFact> hookFacts = [];
                Sdk.DomainContext hookCtx = _hookContext(hookFacts);
                bool castClaimed = _rules.Domains.TryAsk(
                    Sdk.RpgHooks.SpellCombatCast,
                    hookCtx,
                    new Sdk.SpellCombatCastQuery(
                        actor.DisplayName,
                        actor.Id,
                        castSpell.QualifiedId,
                        castPower,
                        castMaxPower,
                        outcome.Succeeded,
                        outcome.Backfired,
                        targets.Select(t => t.Id).ToList(),
                        _round),
                    out Sdk.SpellCombatCastAnswer? combatCastAnswer);
                PublishHookFacts(hookFacts);
                // A hook that took the cast and failed ends it too: the built-in effect doesn't follow.
                if (combatCastAnswer is null ? castClaimed : combatCastAnswer.Handled == true)
                {
                    RaiseCombatActionResolved(
                        actor,
                        use,
                        itemDef,
                        castSpell,
                        isItemUse,
                        isReaction,
                        targets.Select(t => t.Id).ToList(),
                        succeeded: outcome.Succeeded,
                        hit: outcome.Succeeded,
                        outcome: outcome.Succeeded ? "handled" : (outcome.Backfired ? "backfire" : "fizzle"),
                        damageDealt: 0m,
                        hits: outcome.Succeeded ? 1 : 0,
                        misses: outcome.Succeeded ? 0 : 1,
                        defeatedTargets: []);
                    return;
                }
            }

            if (!outcome.Succeeded)
            {
                RaiseCombatActionResolved(
                    actor,
                    use,
                    itemDef,
                    castSpell,
                    isItemUse,
                    isReaction,
                    targets.Select(t => t.Id).ToList(),
                    succeeded: false,
                    hit: false,
                    outcome: outcome.Backfired ? "backfire" : "fizzle",
                    damageDealt: 0m,
                    hits: 0,
                    misses: 1,
                    defeatedTargets: []);
                return;
            }
        }

        if (targets.Count == 0)
        {
            RaiseCombatActionResolved(
                actor,
                use,
                itemDef,
                effectiveSpell,
                isItemUse,
                isReaction,
                [],
                succeeded: false,
                hit: false,
                outcome: "no_target",
                damageDealt: 0m,
                hits: 0,
                misses: 0,
                defeatedTargets: []);
            return;
        }

        IReadOnlyList<Combatant>? actionSelectedTargets = selectedTargets is not null && committedTargetBudget is not null
            ? targets
            : selectedTargets;
        ResolveAction(actor, use, targets, actionSelectedTargets, committedPortions, path, itemDef, effectiveSpell, isItemUse, isReaction);
    }

    private void PayUse(
        Combatant actor,
        UseOption use,
        IReadOnlyDictionary<string, decimal>? committedSpellCosts = null,
        IReadOnlyDictionary<string, decimal>? committedSpellPoolCosts = null,
        bool payItem = true)
    {
        if (payItem)
        {
            PayItemUse(actor, use);
        }

        Definition? pricedSpell = PricedSpellOf(use);
        if (pricedSpell is not null && !actor.CastsLeft.ContainsKey(pricedSpell))
        {
            PaySpell(actor, pricedSpell, committedSpellCosts, committedSpellPoolCosts);
        }

        if (use.Spell is Definition cast)
        {
            actor.Cast(cast);
            if (cast.Json.TryGetProperty("skill", out JsonElement spellSkill))
            {
                RecordSkillPractice(actor, spellSkill.GetString()!, succeeded: true);
            }
        }
        else if (use.DeviceSpell is Definition devCast)
        {
            // Priced devices honor the same prepared-spell consumption policy as field casts (R12010-13).
            if (!use.DeviceIgnoreCosts)
            {
                actor.Cast(devCast);
            }

            if (devCast.Json.TryGetProperty("skill", out JsonElement devSkill))
            {
                RecordSkillPractice(actor, devSkill.GetString()!, succeeded: true);
            }
        }
    }

    /// <summary>Whether a hook took this use of an item, including one that failed after taking it: the built-in use doesn't follow.</summary>
    private bool AskItemUseHook(Combatant actor, UseOption use, IReadOnlyList<Combatant> targets)
    {
        if (use.Item is not Definition usedItem || _hookContext is null)
        {
            return false;
        }

        CombatItem? held = actor.ItemOf(use);
        ItemCopy? itemStateCopy = held?.Copy ?? use.ItemCopy;
        Combatant? target = targets.FirstOrDefault();
        List<RustyTales.Kernel.Facts.PlayFact> hookFacts = [];
        Sdk.DomainContext hookCtx = _hookContext(hookFacts);
        bool useClaimed = _rules.Domains.TryAsk(
            Sdk.RpgHooks.ItemUse,
            hookCtx,
            new Sdk.ItemUseQuery(
                "combat",
                actor.DisplayName,
                actor.Id,
                target?.Id ?? string.Empty,
                usedItem.QualifiedId,
                (held?.Key ?? use.ItemKey) is string rawItemKey ? $"combat:{actor.Id}:{rawItemKey}" : string.Empty,
                itemStateCopy?.Charges ?? -1,
                itemStateCopy?.Count ?? 1,
                itemStateCopy?.Level ?? 0,
                itemStateCopy?.Identified ?? true,
                itemStateCopy?.Cursed ?? false,
                _activeSpellPower,
                itemStateCopy?.State ?? new Dictionary<string, Value>(StringComparer.Ordinal),
                target?.Id),
            out Sdk.ItemUseAnswer? itemUseAnswer);
        PublishHookFacts(hookFacts);
        return itemUseAnswer is null ? useClaimed : itemUseAnswer.Handled == true;
    }

    /// <summary>Routes a zero-target cap device use through <c>item.use</c> before spending a charge (R12010-12).</summary>
    private void HandleZeroTargetItemUse(Combatant actor, UseOption use)
    {
        if (!AskItemUseHook(actor, use, []))
        {
            PayItemUse(actor, use);
        }
    }

    private void PayItemUse(Combatant actor, UseOption use)
    {
        if (actor.ItemOf(use) is CombatItem item)
        {
            if (use.DeviceSpell is Definition devSpell && ItemProperties.ConsumesDeviceSpell(item.Item))
            {
                ItemCopy erased = item.Copy.WithErasedSpell(_rules, devSpell);
                if (erased.ResolvedDeviceSpells(_rules).Count == 0)
                {
                    if (ItemProperties.DecayTo(_rules, item.Item) is Definition replacement)
                    {
                        item.Replace(ItemCopy.Default(replacement));
                        ItemsChanged(actor, item.IsSharedPack);
                        Record(new CombatItemDecayFact(actor.DisplayName, item.Item.Name, replacement.Name), subject: actor);
                    }
                    else
                    {
                        RemoveItem(actor, item);
                    }
                }
                else
                {
                    item.Replace(erased);
                    ItemsChanged(actor, item.IsSharedPack);
                }

                return;
            }

            if (use.DeviceSpell is null
                && ItemProperties.ResolveAmmoSpec(_rules, item.Item, use.Action) is { SelfConsume: true })
            {
                // Self-consuming ammo actions spend (and optionally drop) the item per shot in ConsumeAmmo.
                return;
            }

            int chargesToSpend = use.Item is not null && use.DeviceSpell is not null
                ? ItemProperties.DeviceSpellChargesPerCast(use.Item)
                : 1;
            ConsumeCombatItem(actor, item, chargesToSpend);
        }
    }

    /// <summary>Consumes <c>spec.PerShot</c> units of matching ammunition across equipped, personal, and shared stacks (or decrements <c>loaded_state</c> on the weapon), optionally recording recoverable copies in <see cref="_droppedItems"/>.</summary>
    private void ConsumeAmmo(Combatant actor, UseOption use, ItemProperties.AmmoSpec spec, Combatant? target = null)
    {
        if (spec.LoadedState is string loadedKey)
        {
            CombatItem? weapon = actor.FindWeaponItem(use.ItemCopy);
            if (weapon is not null && weapon.Copy.State.TryGetValue(loadedKey, out Kernel.Expressions.Value stateVal))
            {
                Kernel.Expressions.Value updatedVal = stateVal.Type switch
                {
                    Kernel.Expressions.ExprType.Boolean => Kernel.Expressions.Value.Of(false),
                    Kernel.Expressions.ExprType.Number => Kernel.Expressions.Value.Of(Math.Max(0m, stateVal.Number - Math.Max(1, spec.PerShot))),
                    _ => stateVal,
                };
                weapon.Replace(weapon.Copy.With(loadedKey, updatedVal));
                ItemsChanged(actor, weapon.IsSharedPack);
            }

            return;
        }

        int remainingToSpend = Math.Max(1, spec.PerShot);
        while (remainingToSpend > 0)
        {
            CombatItem? ammo = actor.FindAmmoItems(_rules, spec, use.ItemCopy).FirstOrDefault();
            if (ammo is null)
            {
                break;
            }

            ItemCopy beforeCopy = ammo.Copy;
            int available = ammo.Charges ?? beforeCopy.Count;
            int take = Math.Min(remainingToSpend, Math.Max(1, available));
            bool shouldDrop = ShouldDropConsumedAmmo(actor, use, spec, beforeCopy, target);
            int removedUnits = ConsumeCombatItem(actor, ammo, take);
            if (shouldDrop && removedUnits > 0)
            {
                ItemCopy dropped = beforeCopy.Duplicate().WithCount(removedUnits);
                _droppedItems.Add(new CombatDroppedItem(dropped, spec.DropTo, actor.Creature.Position, actor.Id));
            }

            remainingToSpend -= take;
        }
    }

    private bool ShouldDropConsumedAmmo(Combatant actor, UseOption use, ItemProperties.AmmoSpec spec, ItemCopy copy, Combatant? target)
    {
        if (!spec.CanDropConsumed)
        {
            return false;
        }

        if (spec.DropWhenOwner is Definition owner && spec.DropWhenPath is string path)
        {
            return Evaluate(owner, path, new Scope(actor.Creature, target?.Creature, use.Parameters, Item: copy)).Boolean;
        }

        return true;
    }

    private static Definition? PricedSpellOf(UseOption use) =>
        use.Spell ?? (use.DeviceSpell is Definition devSpell && !use.DeviceIgnoreCosts ? devSpell : null);

    private bool CanKnowDeviceSpell(Combatant actor, UseOption use)
    {
        if (use.DeviceSpell is not Definition devSpell || use.DeviceIgnoreKnown)
        {
            return true;
        }

        if (RustyTales.Core.Domains.SpellAccess.LevelProblem(_rules, actor.Name, actor.Creature, devSpell) is not null)
        {
            return false;
        }

        return RustyTales.Core.Domains.SpellAccess.EffectiveCombatSpells(_rules, actor.Character, actor.Items).Contains(devSpell)
            || actor.Uses.Any(existing => existing.Spell == devSpell);
    }

    private RustyTales.Core.Domains.SpellPowerBounds ResolveUsePowerBounds(Combatant actor, UseOption use, DiceRoller? dice)
    {
        if (use.DeviceSpell is not null && use.Item is not null)
        {
            ItemCopy copy = actor.ItemOf(use)?.Copy ?? use.ItemCopy ?? ItemCopy.Default(use.Item);
            return ItemProperties.ResolveDevicePowerBounds(_rules, actor.Creature, copy, dice);
        }

        if (use.Spell is Definition spell)
        {
            return RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, actor.Creature, spell, dice);
        }

        return new RustyTales.Core.Domains.SpellPowerBounds(1, 1, 1, false);
    }

    /// <summary>Finds an item in the fight by its key (<c>shared:N</c>, <c>pack:N</c>, <c>equip:N</c>, or <c>combat:&lt;actorId&gt;:&lt;key&gt;</c>).</summary>
    internal (Combatant Owner, CombatItem Item)? FindLiveCombatItem(string placeKey, Combatant? preferred = null)
    {
        if (string.IsNullOrWhiteSpace(placeKey))
        {
            return null;
        }

        string trimmed = placeKey.Trim();
        Combatant? targetOwner = preferred ?? _activeActor;
        string itemKey = trimmed;
        bool explicitOwner = false;
        if (trimmed.StartsWith("combat:", StringComparison.OrdinalIgnoreCase))
        {
            string rest = trimmed[7..];
            int sep = rest.IndexOf(':');
            if (sep <= 0 || sep + 1 >= rest.Length)
            {
                return null;
            }

            targetOwner = CombatantById(rest[..sep]);
            itemKey = rest[(sep + 1)..];
            explicitOwner = true;
        }

        if (targetOwner is not null
            && targetOwner.Items.FirstOrDefault(i => string.Equals(i.Key, itemKey, StringComparison.Ordinal)) is CombatItem ownItem)
        {
            return (targetOwner, ownItem);
        }

        if (explicitOwner || (!itemKey.StartsWith("shared:", StringComparison.OrdinalIgnoreCase) && targetOwner is not null))
        {
            return null;
        }

        foreach (Combatant member in Everyone)
        {
            if (member.Items.FirstOrDefault(i => string.Equals(i.Key, itemKey, StringComparison.Ordinal)) is CombatItem found)
            {
                return (member, found);
            }
        }

        return null;
    }

    /// <summary>Gives <paramref name="owner"/>'s item its new state, and takes it away when that leaves nothing of it.</summary>
    internal void UpdateItem(Combatant owner, CombatItem item, ItemCopy updated)
    {
        if ((updated.State.TryGetValue(ItemStates.Count, out Value countVal) && countVal.Number <= 0)
            || (updated.Charges is int remCharges && remCharges <= 0 && !ItemProperties.IsRechargeable(updated.Item)))
        {
            RemoveItem(owner, item);
            return;
        }

        item.Replace(updated);
        ItemsChanged(owner, item.IsSharedPack);
    }

    /// <summary>Takes an item from <paramref name="owner"/>: it was used up, broke or was taken.</summary>
    internal void RemoveItem(Combatant owner, CombatItem item)
    {
        item.Remove();
        ItemsChanged(owner, item.IsSharedPack);
    }

    private void ItemsChanged(Combatant owner, bool shared)
    {
        foreach (Combatant member in shared ? _sides[owner.Side].Members : [owner])
        {
            member.RefreshSheet();
            member.RefreshUsesAndReactions(_rules, _combat);
        }
    }

    /// <summary>Finds a live combatant by its ID.</summary>
    internal Combatant? CombatantById(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        return Everyone.FirstOrDefault(member => string.Equals(member.Id, token, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Applies inline script operations directly against a live combatant copy during combat hooks.</summary>
    internal void ApplyScriptOperationsToCombatant(Combatant targetCombatant, Definition owner, string path, JsonElement operations)
    {
        Combatant actor = _activeActor ?? targetCombatant;
        Scope scope = new(
            actor.Creature,
            targetCombatant.Creature,
            Spell: _activeSpell,
            SpellPower: _activeSpellPower,
            SpellMaxPower: _activeSpellMaxPower);
        RunOperations(owner, operations, path, scope, actor, targetCombatant);
        CheckDefeated(targetCombatant);
        if (!ReferenceEquals(actor, targetCombatant))
        {
            CheckDefeated(actor);
        }
    }

    private void PublishHookFacts(List<RustyTales.Kernel.Facts.PlayFact> hookFacts)
    {
        foreach (RustyTales.Kernel.Facts.PlayFact fact in hookFacts)
        {
            Record(new CombatHookFact(fact.Kind, fact.Describe(), fact.TraceOnly));
        }

        // A hook can change a fighter's character by its ID.
        RefreshSheets();
    }

    private int ConsumeCombatItem(Combatant actor, CombatItem item, int chargesToSpend)
    {
        ItemCopy beforeCopy = item.Copy;
        Definition original = item.Item;
        bool trackedUses = item.Charges is not null || ItemProperties.DecayChance(original) is not null;
        int before = _dice.Rolls.Count;
        (ItemCopy? remaining, Definition? decayedTo) = ItemProperties.ConsumeOneUse(_rules, beforeCopy, _dice, chargesToSpend);
        int removedUnits;
        if (remaining is null)
        {
            RemoveItem(actor, item);
            removedUnits = beforeCopy.Count;
        }
        else
        {
            item.Replace(remaining);
            ItemsChanged(actor, item.IsSharedPack);
            removedUnits = decayedTo is null && remaining.Item == original && remaining.Count < beforeCopy.Count
                ? beforeCopy.Count - remaining.Count
                : 0;
        }

        if (decayedTo is not null || (remaining is null && trackedUses))
        {
            Record(new CombatItemDecayFact(actor.DisplayName, original.Name, decayedTo?.Name), before, actor);
        }

        return removedUnits;
    }

    private CheckResult MakeCheck(
        Definition check,
        Combatant by,
        Combatant against,
        decimal extra = 0,
        CheckOperationContext? context = null,
        decimal targetExtra = 0,
        HitLocationResult? hit = null)
    {
        int before = _dice.Rolls.Count;
        CheckResult result = Located(check, "$", () => _evaluator.Check(check, by.Creature, against.Creature, extra, targetExtra, hit));
        by.Creature.Rolled[check.Id] = by.Creature.Rolled.GetValueOrDefault(check.Id) + 1;
        Record(new CheckFact(by.DisplayName, check.Name, result), before, by, [against]);
        result = PostRoll(check, by, against, result, context);
        PracticeCheckedSkill(check, by, result);
        return result;
    }

    private void RecordSkillPractice(Combatant by, string skill, bool succeeded)
    {
        int before = _dice.Rolls.Count;
        SkillImprovement? result = CharacterRules.PracticeSkill(_rules, by.Character, skill, succeeded, _dice, []);
        if (result is { Improved: true, Amount: > 0 })
        {
            by.RefreshSheet();
            string skillName = _rules.Stats.TryGetValue(skill, out Stat? stat) ? stat.Definition.Name : skill;
            decimal total = _evaluator.Stat(by.Creature, skill).Number;
            Record(new CombatSkillImprovedFact(by.DisplayName, skillName, result.Amount, total), before, by);
        }
    }

    /// <summary>
    /// Chooses at most one affordable post-roll option by its ruleset score.
    /// The check fact keeps the final result while a separate fact records the
    /// resource and effect, so a transcript can explain why the result changed.
    /// </summary>
    private CheckResult PostRoll(
        Definition check,
        Combatant by,
        Combatant against,
        CheckResult result,
        CheckOperationContext? context = null)
    {
        if (!check.Json.TryGetProperty("post_roll", out JsonElement options))
        {
            return result;
        }

        List<PostRollCandidate> legal = BuildPostRollCandidates(check, by, against, result);
        if (by.Controller == CombatControlMode.Manual && legal.Count > 0)
        {
            SuspendPostRoll(check, by, against, result, legal, context);
        }

        PostRollCandidate? best = legal
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .FirstOrDefault();
        if (best is null)
        {
            return result;
        }
        return ApplyPostRollOption(check, by, against, result, best);
    }

    private void Run(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant? target, Combatant? source = null)
    {
        string op = operation.GetProperty("op").GetString()!;
        Combatant who = operation.TryGetProperty("to", out JsonElement to) && to.GetString() == "self" ? actor : target ?? actor;
        if (op == "check")
        {
            RunCheck(owner, operation, path, scope, actor, target, source);
            return;
        }

        if (op == "resist_save")
        {
            RunResistSave(owner, operation, path, scope, actor, target, source);
            return;
        }

        if (op == "apply_combat_effect")
        {
            ApplyCombatEffectOperation(owner, operation, path, scope, actor, who);
            return;
        }

        if (op == "remove_combat_effect")
        {
            RemoveCombatEffectOperation(operation, who);
            return;
        }

        if (op == "move")
        {
            Move(owner, operation, path, scope, actor, target);
            return;
        }

        if (op == "flee")
        {
            Escape(who);
            return;
        }

        if (op == "if")
        {
            string branch = Evaluate(owner, $"{path}.when", scope).Boolean ? "then" : "else";
            if (operation.TryGetProperty(branch, out JsonElement operations))
            {
                RunOperations(owner, operations, $"{path}.{branch}", scope, actor, target, source);
            }

            return;
        }

        int before = _dice.Rolls.Count;
        if (op == "damage")
        {
            Definition track = operation.TryGetProperty("track", out _) ? _rules.Reference(owner, $"{path}.track") : _track;
            string? damageType = operation.TryGetProperty("damage_type", out JsonElement typeElement) ? typeElement.GetString() : null;
            decimal amount = Math.Max(0, Number(owner, $"{path}.amount", scope));
            DealDamage(owner, path, scope, who, source ?? actor, track, damageType, amount, before);
            return;
        }

        Located(owner, path, () => Apply(owner, operation, path, scope, op, who, actor, source, before));
        if (op == "apply_condition" && _rules.Reference(owner, $"{path}.condition") is Definition applied && applied.Json.TryGetProperty("on_apply", out JsonElement onApply))
        {
            int rollsApplied = _dice.Rolls.Count;
            int factsApplied = _facts.Count;
            // The condition holder remains self/to-self for its data, while
            // source carries the creature whose action caused this nested
            // damage. This lets a hit reaction answer damage hidden inside an
            // instant condition without changing condition expression scope.
            RunOperations(applied, onApply, "$.on_apply", ConditionScope(who, applied), who, null, source ?? actor);
            if (IsInstant(applied))
            {
                who.Creature.InstantConditionValues.Remove(applied);

                // An instant condition records nothing of its own, so the dice its values rolled show with what it did first.
                if (rollsApplied > before && _facts.Count > factsApplied)
                {
                    _facts[factsApplied] = _facts[factsApplied] with { Rolls = [.. _dice.Rolls.Skip(before).Take(rollsApplied - before), .. _facts[factsApplied].Rolls] };
                }
            }
        }

        ReactToHarm(who, source ?? actor, damage: 0);
    }

    private bool Apply(Definition owner, JsonElement operation, string path, Scope scope, string op, Combatant who, Combatant actor, Combatant? source, int before)
    {
        switch (op)
        {
            case "set_item_state":
            {
                string stateKey = operation.GetProperty("state").GetString()!;
                string? placeKey = operation.TryGetProperty("place", out JsonElement placeEl) && placeEl.ValueKind == JsonValueKind.String
                    ? placeEl.GetString()
                    : null;
                (Combatant Owner, CombatItem Item)? resolved = placeKey is not null
                    ? FindLiveCombatItem(placeKey, who)
                    : null;
                if (resolved is null && scope.Item is ItemCopy implicitCopy && who.FindWeaponItem(implicitCopy) is CombatItem implicitItem)
                {
                    resolved = (who, implicitItem);
                }

                if (resolved is null && operation.TryGetProperty("slot", out JsonElement slotEl) && slotEl.ValueKind == JsonValueKind.String)
                {
                    string slotId = slotEl.GetString()!;
                    HashSet<string>? slotKinds = null;
                    if (_rules.Find(DefinitionTypes.Slot, slotId, out _) is Definition slotDef
                        && slotDef.Json.TryGetProperty("kinds", out JsonElement kindsEl)
                        && kindsEl.ValueKind == JsonValueKind.Array)
                    {
                        slotKinds = kindsEl.EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
                    }

                    CombatItem? slotMatch = who.Items.FirstOrDefault(ci =>
                        !ci.IsSharedPack
                        && ci.Copy.Carries(stateKey)
                        && ci.Item.Json.TryGetProperty("kind", out JsonElement kEl)
                        && kEl.ValueKind == JsonValueKind.String
                        && (string.Equals(kEl.GetString(), slotId, StringComparison.Ordinal) || (slotKinds?.Contains(kEl.GetString()!) == true)));
                    if (slotMatch is not null)
                    {
                        resolved = (who, slotMatch);
                    }
                }

                if (resolved is null && operation.TryGetProperty("item", out _))
                {
                    Definition reqItem = _rules.Reference(owner, $"{path}.item");
                    CombatItem? itemMatch = who.Items.FirstOrDefault(ci => ci.Item == reqItem && ci.Copy.Carries(stateKey));
                    if (itemMatch is not null)
                    {
                        resolved = (who, itemMatch);
                    }
                }

                if (resolved is not (Combatant itemOwner, CombatItem held))
                {
                    return false;
                }

                if (!held.Copy.Carries(stateKey))
                {
                    return false;
                }

                UpdateItem(itemOwner, held, held.Copy.With(stateKey, Evaluate(owner, $"{path}.value", scope with { Item = held.Copy })));
                return false;
            }
            case "heal":
            {
                Definition track = operation.TryGetProperty("track", out _) ? _rules.Reference(owner, $"{path}.track") : _track;
                decimal amount = Math.Max(0, Number(owner, $"{path}.amount", scope));
                decimal healed = TrackOperations.Heal(_evaluator, who.Creature, track, amount);
                Record(new HealFact(who.DisplayName, track, healed, who.Creature.Track(track.Id).Current!.Value), before, who);
                break;
            }

            case "set_track":
            {
                Definition track = operation.TryGetProperty("track", out _) ? _rules.Reference(owner, $"{path}.track") : _track;
                decimal targetValue = Number(owner, $"{path}.value", scope);
                decimal delta = TrackOperations.Set(_evaluator, who.Creature, track, targetValue);
                decimal now = who.Creature.Track(track.Id).Current ?? 0m;
                if (delta > 0m)
                {
                    Record(new HealFact(who.DisplayName, track, delta, now), before, who);
                }
                else if (delta < 0m)
                {
                    Record(new DamageFact(who.DisplayName, track, -delta, now), before, source ?? actor, [who]);
                }

                break;
            }

            case "kill":
            {
                if (!who.Creature.Durable.Dead)
                {
                    who.Creature.Durable.Dead = true;
                    Record(new DeathFact(who.DisplayName, Revived: false), subject: actor, targets: [who]);
                }

                break;
            }

            case "revive":
            {
                Definition track = operation.TryGetProperty("track", out _) ? _rules.Reference(owner, $"{path}.track") : _track;
                decimal amount = operation.TryGetProperty("amount", out _) ? Number(owner, $"{path}.amount", scope) : 1;
                if (TrackOperations.Revive(_evaluator, who.Creature, track, amount))
                {
                    Record(new DeathFact(who.DisplayName, Revived: true), before, actor, [who]);
                }

                break;
            }

            case "set_attitude":
            {
                if (Attitudes.Set(who.Character, operation, actor.Character.Id, id => CombatantById(id)?.DisplayName) is AttitudeSetFact set)
                {
                    Record(new AttitudeFact(who.DisplayName, set.TowardName, set.Attitude, set.Reason), subject: actor, targets: [who]);
                }

                break;
            }

            case "apply_condition" when IsInstant(_rules.Reference(owner, $"{path}.condition")):
            {
                // An instant condition is never held: its values last only while its on_apply runs (see Run).
                Definition condition = _rules.Reference(owner, $"{path}.condition");
                who.Creature.InstantConditionValues[condition] = operation.TryGetProperty("values", out JsonElement given)
                    ? given.EnumerateObject().ToDictionary(value => value.Name, value => Number(owner, $"{path}.values.{value.Name}", scope))
                    : [];
                break;
            }

            case "apply_condition":
            {
                Definition condition = _rules.Reference(owner, $"{path}.condition");
                decimal? rounds = operation.TryGetProperty("rounds", out _) ? Number(owner, $"{path}.rounds", scope) : null;
                // Values are worked out now, by whoever applies the condition; the rest keep their defaults.
                Dictionary<string, decimal>? boundValues = operation.TryGetProperty("values", out JsonElement values)
                    ? values.EnumerateObject().ToDictionary(value => value.Name, value => Number(owner, $"{path}.values.{value.Name}", scope))
                    : null;
                bool wasForRounds = who.ActiveConditions.Find(condition)?.TurnsLeft is not null;
                who.ActiveConditions.Apply(condition, null, boundValues, replaceValues: true, replaceExpiry: false);
                if (rounds is decimal timed)
                {
                    HoldForRounds(who, condition, timed);
                    if (who == _turn)
                    {
                        who.AppliedThisTurn.Add(condition);
                    }
                }
                else if (wasForRounds)
                {
                    who.ActiveConditions.ClearExpiry(condition);
                }

                Record(new ConditionFact(who.DisplayName, condition.Name, true, rounds, condition), before, who);
                break;
            }

            case "grant_budget":
            {
                string budget = operation.GetProperty("budget").GetString()!;
                decimal amount = Number(owner, $"{path}.amount", scope);
                decimal spend = Number(owner, $"{path}.spend", scope);
                if (amount < 0 || amount != decimal.Truncate(amount) || spend <= 0)
                {
                    throw new RuleFailure(new ModuleDiagnostic("combat.grant-budget", "grant_budget needs a whole non-negative budget amount and a positive resource spend.", owner.Module, owner.File, path));
                }

                Definition resource = _rules.Reference(owner, $"{path}.track");
                TrackValue value = who.Creature.Track(resource.Id);
                decimal left = _evaluator.TrackCurrent(who.Creature, resource);
                if (left < spend)
                {
                    throw new RuleFailure(new ModuleDiagnostic("combat.grant-budget", $"{who.Name} has {left} {resource.Name.ToLowerInvariant()} but the operation spends {spend}.", owner.Module, owner.File, path));
                }

                value.Current = left - spend;
                Record(new SpentFact(who.DisplayName, resource, spend, value.Current.Value), before, who);
                who.Budget[budget] = who.Budget.GetValueOrDefault(budget) + (int)amount;
                break;
            }

            case "reduce_damage":
            {
                if (_interrupted.LastOrDefault()?.Damage is not PendingDamage pending || pending.Target != who)
                {
                    throw new RuleFailure(new ModuleDiagnostic("combat.reduce-damage", "reduce_damage can only run from a reaction triggered by hit while damage is pending.", owner.Module, owner.File, path));
                }

                if (operation.TryGetProperty("amount", out _))
                {
                    decimal amount = Number(owner, $"{path}.amount", scope);
                    if (amount < 0)
                    {
                        throw new RuleFailure(new ModuleDiagnostic("combat.reduce-damage", "reduce_damage amount cannot be negative.", owner.Module, owner.File, $"{path}.amount"));
                    }

                    pending.Amount = Math.Max(0, pending.Amount - amount);
                }

                if (operation.TryGetProperty("fraction", out _))
                {
                    decimal fraction = Number(owner, $"{path}.fraction", scope);
                    if (fraction < 0 || fraction > 1)
                    {
                        throw new RuleFailure(new ModuleDiagnostic("combat.reduce-damage", "reduce_damage fraction must be from 0 to 1.", owner.Module, owner.File, $"{path}.fraction"));
                    }

                    pending.Amount *= fraction;
                }

                if (operation.TryGetProperty("shield_track", out _))
                {
                    Definition shield = _rules.Reference(owner, $"{path}.shield_track");
                    decimal remaining = pending.Amount;
                    TrackValue value = who.Creature.Track(shield.Id);
                    decimal current = _evaluator.TrackCurrent(who.Creature, shield);
                    decimal lowered = current - remaining;
                    if (_evaluator.TrackMin(who.Creature, shield) is decimal floor && lowered < floor)
                    {
                        lowered = Math.Min(current, floor);
                    }

                    value.Current = lowered;
                    if (current != lowered)
                    {
                        Combatant shieldSource = source ?? actor;
                        Record(new DamageFact(who.DisplayName, shield, current - lowered, lowered), before, shieldSource, [who]);
                    }
                }

                break;
            }

            case "summon":
            {
                ApplySummon(owner, operation, path, scope, actor, before);
                break;
            }

            case "identify_enemies":
            {
                ApplyIdentifyEnemies(operation, actor, who, before);
                break;
            }

            case "alter_stat":
            {
                string stat = operation.GetProperty("stat").GetString()!;
                decimal delta = Number(owner, $"{path}.amount", scope);
                if (delta != 0 && AlterStat(who, stat, null, delta, out decimal appliedDelta, out decimal after))
                {
                    Record(new StatAlteredFact(who.DisplayName, stat, appliedDelta, after), before, actor, [who]);
                }

                break;
            }

            case "alter_level":
            {
                int applied = AlterLevel(who, (int)decimal.Truncate(Number(owner, $"{path}.amount", scope)), out int newLevel);
                if (applied != 0)
                {
                    Record(new LevelAlteredFact(who.DisplayName, applied, newLevel), before, actor, [who]);
                }

                break;
            }

            case "place_field":
            {
                ApplyPlaceField(owner, operation, path, scope, actor, who, before);
                break;
            }

            case "dispel_field":
            {
                ApplyDispelField(owner, operation, path, scope, actor, who, before);
                break;
            }

            case "switch_side":
            {
                ApplySwitchSide(owner, operation, path, scope, actor, who, before);
                break;
            }

            case "transform":
            {
                ApplyTransform(owner, operation, path, scope, actor, who, before);
                break;
            }

            case "time_stop":
            {
                ApplyTimeStop(owner, operation, path, scope, actor, before);
                break;
            }

            case "map_set":
            case "map_add":
            case "map_remove":
            case "bit_set":
            case "bit_toggle":
            {
                ApplyKeyedStateOperation(op, owner, operation, path, scope, actor, who);
                break;
            }

            case "set_lighting":
            {
                ApplySetCombatLighting(owner, operation, path, scope, actor, before);
                break;
            }

            case "transfer_item":
            {
                if (operation.TryGetProperty("place", out _))
                {
                    // Campaign EntityPlace handles are not supported in turn-based combat; never silently take a different copy.
                    break;
                }

                CombatItem? stolen = who.Items.FirstOrDefault(item =>
                    !operation.TryGetProperty("item", out _) || item.Item == _rules.Reference(owner, $"{path}.item"));
                if (stolen is not null)
                {
                    RemoveItem(who, stolen);
                    World.Stow(stolen.Copy, actor.Character);
                    ItemsChanged(actor, shared: true);
                    Record(new ItemTransferredFact(actor.DisplayName, who.DisplayName, stolen.DisplayName), before, actor, [who]);
                }

                break;
            }

            case "remove_condition":
            {
                Definition condition = _rules.Reference(owner, $"{path}.condition");
                if (who.ActiveConditions.Remove(condition))
                {
                    Record(new ConditionFact(who.DisplayName, condition.Name, false, null, condition), subject: who);
                }

                break;
            }

            default:
            {
                throw new RuleFailure(new ModuleDiagnostic("combat.operation", $"Operation '{op}' is not supported in combat.", owner.Module, owner.File, path));
            }
        }

        return true;
    }

    private void ApplySummon(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, int before)
    {
        Definition template = _rules.Reference(owner, $"{path}.character");
        string groupMode = operation.TryGetProperty("group", out JsonElement groupEl) ? groupEl.GetString()! : "same";
        string? unknownBase = Combatant.UnknownNameOf(template);
        bool identified = groupMode == "same" && actor.Creature.Template == template
            ? actor.Identified
            : unknownBase is null;
        string visibleName = identified ? template.Name : (unknownBase ?? template.Name);

        if (operation.TryGetProperty("chance", out _))
        {
            decimal chance = Number(owner, $"{path}.chance", scope);
            if (chance <= 0m || (chance < 1m && !_dice.Chance(chance)))
            {
                Record(new SummonFact(actor.DisplayName, visibleName, 0, []), before, actor);
                return;
            }
        }

        decimal rawCount = operation.TryGetProperty("count", out _) ? Number(owner, $"{path}.count", scope) : 1m;
        Campaigns.SceneOperations.CheckSummon(owner, path, rawCount, operation.TryGetProperty("lasts_ms", out _) ? Number(owner, $"{path}.lasts_ms", scope) : null, out long? lastsMs);
        int count = (int)rawCount;
        if (count == 0)
        {
            Record(new SummonFact(actor.DisplayName, visibleName, 0, []), before, actor);
            return;
        }

        int? explicitRow = operation.TryGetProperty("row", out JsonElement rowEl) ? rowEl.GetInt32() : null;
        CombatSide side = _sides[actor.Side];
        int targetGroup = groupMode == "new"
            ? (side.Members.Count > 0 ? side.Members.Max(member => member.Group) + 1 : 0)
            : actor.Group;
        // On a board, a summon stands on the row it names, else its summoner's line for "same",
        // else a new line behind the side's deepest.
        (int X, int Y)[] spots = side.Members.Where(member => member.Board is not null).Select(member => member.Board!.Value).ToArray();
        int? boardLine = BoardWidth(_combat) is null
            ? null
            : explicitRow is int named
                ? (spots.Length == 0 ? 0 : spots.Min(spot => spot.Y)) + named - 1
                : groupMode == "same" && actor.Board is (_, int summonerLine)
                    ? summonerLine
                    : spots.Length == 0 ? 0 : spots.Max(spot => spot.Y) + 1;

        HashSet<string> usedNames = Everyone.Select(member => member.Name).ToHashSet(StringComparer.Ordinal);
        HashSet<string> usedUnknown = Everyone
            .Select(member => member.UnknownName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.Ordinal);
        HashSet<Cell> occupied = _field is not null && !_field.Zones
            ? Everyone
                .Where(member => !member.Defeated && member.Creature.Position is not null)
                .Select(member => member.Creature.Position!.Value)
                .ToHashSet()
            : [];
        List<Combatant> updatedMembers = [.. side.Members];
        List<Combatant> spawned = [];

        for (int i = 0; i < count; i++)
        {
            Cell? placed = null;
            if (_field is not null)
            {
                placed = FindSummonCell(actor.Creature.Position, occupied);
                if (placed is null)
                {
                    break;
                }
            }

            string uniqueName = NextSummonName(template.Name, usedNames);
            Character arrival = World.Make(template, uniqueName, _evaluator);
            if (lastsMs is long lasts)
            {
                World.Bind(arrival, actor.Character, lasts, operation.TryGetProperty("items", out JsonElement items) ? items.GetString() : null);
            }

            Combatant newbie = Combatant.FromCharacter(_rules, arrival);
            newbie.Side = actor.Side;
            newbie.Group = targetGroup;
            newbie.ExplicitRow = explicitRow;
            if (boardLine is int summonLine)
            {
                newbie.Board = (NextFree(new CombatSide(side.Name, updatedMembers), summonLine), summonLine);
                int front = updatedMembers.Where(member => member.Board is not null).Select(member => member.Board!.Value.Y).Append(summonLine).Min();
                newbie.Row = summonLine - front + 1;
            }
            else
            {
                newbie.Row = explicitRow ?? actor.Row;
            }
            newbie.Identified = identified;
            newbie.Summoned = true;
            if (unknownBase is not null)
            {
                newbie.UnknownName = NextSummonName(unknownBase, usedUnknown);
            }

            StartCombatTracks(newbie);
            newbie.RefreshUsesAndReactions(_rules, _combat);
            if (_field is not null)
            {
                newbie.Creature.Position = placed;
                if (placed is Cell cell && !_field.Zones)
                {
                    occupied.Add(cell);
                }
            }

            updatedMembers.Add(newbie);
            spawned.Add(newbie);
            if (!ElectiveInitiative && _combat.Json.TryGetProperty("initiative_each", out JsonElement each) && each.GetString() == "combat")
            {
                _order.Add(newbie);
            }
        }

        if (spawned.Count > 0)
        {
            _sides[actor.Side] = new CombatSide(side.Name, updatedMembers);
            UpdateDepths();
        }

        Record(new SummonFact(actor.DisplayName, visibleName, spawned.Count, spawned.Select(member => member.DisplayName).ToList()), before, actor, spawned);
    }

    private static string NextSummonName(string baseName, HashSet<string> taken)
    {
        if (taken.Add(baseName))
        {
            return baseName;
        }

        for (int n = 2; ; n++)
        {
            string candidate = $"{baseName} {n}";
            if (taken.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private Cell? FindSummonCell(Cell? origin, HashSet<Cell> occupied)
    {
        if (_field is null)
        {
            return null;
        }

        if (_field.Zones)
        {
            return origin ?? new Cell(0, 0);
        }

        Cell start = origin ?? new Cell(_field.Width - 1, _field.Height / 2);
        Queue<Cell> queue = new();
        HashSet<Cell> visited = [start];
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            Cell current = queue.Dequeue();
            if (_field.Contains(current) && _field.Passable(current) && !occupied.Contains(current))
            {
                return current;
            }

            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0)
                    {
                        continue;
                    }

                    Cell next = new(current.X + dx, current.Y + dy);
                    if (_field.Contains(next) && visited.Add(next))
                    {
                        queue.Enqueue(next);
                    }
                }
            }
        }

        return null;
    }

    private void ApplyIdentifyEnemies(JsonElement operation, Combatant actor, Combatant who, int before)
    {
        string scope = operation.TryGetProperty("scope", out JsonElement scopeEl) ? scopeEl.GetString()! : "group";
        IEnumerable<Combatant> targets = scope switch
        {
            "all" => Everyone.Where(member => !member.Defeated && member.Side != actor.Side),
            "target" => who.Side != actor.Side ? [who] : [],
            _ => who.Side != actor.Side
                ? Everyone.Where(member => !member.Defeated && member.Side == who.Side && member.Group == who.Group)
                : Everyone.Where(member => !member.Defeated && member.Side != actor.Side),
        };

        List<Combatant> revealed = [];
        List<string> revealedNames = [];
        foreach (Combatant enemy in targets)
        {
            if (enemy.Identified)
            {
                continue;
            }

            enemy.Identified = true;
            revealed.Add(enemy);
            string label = enemy.Creature.Template?.Name ?? enemy.Name;
            if (!revealedNames.Contains(label, StringComparer.Ordinal))
            {
                revealedNames.Add(label);
            }
        }

        Record(new IdentifyEnemiesFact(actor.DisplayName, revealedNames), before, actor, revealed);
    }

    private void RunCheck(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant? target, Combatant? source)
    {
        Definition check = _rules.Reference(owner, $"{path}.check");
        bool bySelf = operation.TryGetProperty("by", out JsonElement by) && by.GetString() == "self";
        Combatant roller = bySelf ? actor : target ?? actor;
        Combatant other = bySelf ? target ?? actor : actor;
        decimal extra = operation.TryGetProperty("bonus", out _) ? Number(owner, $"{path}.bonus", scope) : 0;
        CheckResult result = MakeCheck(
            check,
            roller,
            other,
            extra,
            new CheckOperationContext(owner, path, scope, actor, target, source));
        if (operation.GetProperty("outcomes").TryGetProperty(result.Tier, out JsonElement operations))
        {
            RunOperations(owner, operations, $"{path}.outcomes.{result.Tier}", scope with { Check = result, Outer = scope.Check }, actor, target, source);
        }
    }

    /// <summary>The creature leaves the fight, not felled: it can't be targeted or come back. Whoever on its side is bound to it goes too.</summary>
    private void Escape(Combatant creature)
    {
        if (_plan is { Held: true } plan)
        {
            plan.Leaving.Add(creature.Id);
            return;
        }

        creature.Escaped = true;
        StopCountingTurns(creature);
        creature.Defeated = true;
        UpdateDepths();
        Record(new EscapedFact(creature.DisplayName), subject: creature);
        foreach (Combatant follower in _sides[creature.Side].Members.Where(member => !member.Defeated && World.BoundTo(member.Character) == creature.Id).ToList())
        {
            Escape(follower);
        }

        if (!_sides[creature.Side].Members.Any(member => !member.Defeated))
        {
            _fledSide = creature.Side;
        }
    }

    /// <summary><paramref name="creature"/> is gone from the world, and so from the fight: nobody felled it and it didn't flee.</summary>
    internal void Depart(Combatant creature)
    {
        creature.Escaped = true;
        StopCountingTurns(creature);
        creature.Defeated = true;
        UpdateDepths();
        Record(new DepartedFact(creature.DisplayName), subject: creature);
    }

    private bool ShouldFlee(Combatant actor)
    {
        if (!_combat.Json.TryGetProperty("flee", out JsonElement rules))
        {
            return false;
        }

        string side = actor.Side == 0 ? "party" : "enemies";
        int index = 0;
        foreach (JsonElement rule in rules.EnumerateArray())
        {
            if (rule.GetProperty("side").GetString() == side
                && Evaluate(_combat, $"$.flee[{index}].when", new Scope(actor.Creature, null)).Boolean)
            {
                return true;
            }

            index++;
        }

        return false;
    }

    /// <summary>
    /// The least movement from each open cell to a cell within
    /// <paramref name="within"/> of the goal and in sight of it (0 there),
    /// going round impassable terrain and <paramref name="blocked"/> cells.
    /// When a wall barrier completely separates <paramref name="start"/> from
    /// the goal, falls back first to a reachable wall-opening encounter trigger
    /// and otherwise to the closest reachable cell to the goal.
    /// </summary>
    private Dictionary<Cell, int> CostsToReach(Combatant actor, Cell start, Cell goal, decimal within, HashSet<Cell> blocked, Combatant? goalCombatant = null)
    {
        int actorW = actor.FootprintWidth;
        int actorH = actor.FootprintHeight;
        int goalW = goalCombatant?.FootprintWidth ?? 1;
        int goalH = goalCombatant?.FootprintHeight ?? 1;

        List<Cell> goals = [];
        foreach (Cell cell in _field!.AllCells())
        {
            // A positive reach stops beside the target; within 0 means the
            // actor must enter the target's cell, which is valid for zones.
            if (_field.FootprintDistance(cell, actorW, actorH, goal, goalW, goalH) <= within
                && (within <= 0 || cell != goal)
                && _field.CanOccupy(cell, actorW, actorH, blocked)
                && _field.CanSeeFootprint(cell, actorW, actorH, goal, goalW, goalH))
            {
                goals.Add(cell);
            }
        }

        Dictionary<Cell, int> costs = _field.CostsToGoals(goals, actorW, actorH, blocked);
        if (costs.ContainsKey(start) || _field.Zones)
        {
            return costs;
        }

        // Sealed barrier fallback: prefer a reachable wall-opening encounter trigger,
        // otherwise advance to the reachable cell closest to the target.
        HashSet<Cell> reachable = _field.FloodFill(start, actorW, actorH, blocked);
        if (actorW == 1 && actorH == 1 && !_field.HasMultiStory)
        {
            List<GridCell> triggerGoals = ReachableWallOpeningTriggers(actor, start, reachable.Select(c => (GridCell)c).ToHashSet());
            if (triggerGoals.Count > 0)
            {
                return _field.CostsToGoals(triggerGoals.Select(g => (Cell)g), actorW, actorH, blocked);
            }
        }

        int startDistance = _field.FootprintDistance(start, actorW, actorH, goal, goalW, goalH);
        int bestDistance = startDistance;
        List<Cell> closest = [];
        foreach (Cell candidate in reachable)
        {
            if (candidate == start)
            {
                continue;
            }

            int distance = _field.FootprintDistance(candidate, actorW, actorH, goal, goalW, goalH);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                closest.Clear();
                closest.Add(candidate);
            }
            else if (distance == bestDistance && distance < startDistance)
            {
                closest.Add(candidate);
            }
        }

        if (closest.Count > 0)
        {
            return _field.CostsToGoals(closest, actorW, actorH, blocked);
        }

        return costs;
    }

    private List<GridCell> ReachableWallOpeningTriggers(Combatant actor, Cell start, HashSet<GridCell> reachable)
    {
        if (_encounter is null || _field is null || !_encounter.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return [];
        }

        List<GridCell> triggerGoals = [];
        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            string path = $"$.triggers[{index}]";
            if (!trigger.TryGetProperty("open", out JsonElement openEl))
            {
                index++;
                continue;
            }

            bool opensClosedCell = false;
            foreach (JsonElement cellEl in openEl.EnumerateArray())
            {
                Cell targetCell = new(cellEl[0].GetInt32(), cellEl[1].GetInt32());
                if (!_field.Passable(targetCell))
                {
                    opensClosedCell = true;
                    break;
                }
            }

            if (!opensClosedCell)
            {
                index++;
                continue;
            }

            string side = trigger.TryGetProperty("side", out JsonElement sideEl) ? sideEl.GetString()! : "party";
            bool sideMatches = side switch
            {
                "party" => actor.Side == 0,
                "enemies" => actor.Side != 0,
                _ => true,
            };
            bool once = !trigger.TryGetProperty("once", out JsonElement onceEl) || onceEl.GetBoolean();
            if (!sideMatches || (once && _firedTriggers.Contains(index)))
            {
                index++;
                continue;
            }

            if (trigger.TryGetProperty("when", out _) && !EvaluateBool(_encounter, $"{path}.when", TriggerScope(actor)))
            {
                index++;
                continue;
            }

            JsonElement atEl = trigger.GetProperty("at");
            GridCell triggerCell = new(atEl[0].GetInt32(), atEl[1].GetInt32());
            if (triggerCell != (GridCell)start && reachable.Contains(triggerCell))
            {
                triggerGoals.Add(triggerCell);
            }

            index++;
        }

        return triggerGoals;
    }

    private static bool IsInstant(Definition condition) => condition.Json.TryGetProperty("instant", out JsonElement instant) && instant.GetBoolean();

    /// <summary>What a condition's own operations read: its holder as self, and the values it was applied with.</summary>
    private static Scope ConditionScope(Combatant holder, Definition condition)
    {
        return new Scope(holder.Creature, null, ConditionValues: Evaluator.ConditionValuesOf(holder.Creature, condition));
    }

    private decimal Number(Definition owner, string path, Scope scope) => Evaluate(owner, path, scope).Number;

    private Value Evaluate(Definition owner, string path, Scope scope)
    {
        Scope effective = _activeSpell is not null && scope.Spell is null
            ? scope with { Spell = _activeSpell, SpellPower = _activeSpellPower, SpellMaxPower = _activeSpellMaxPower }
            : scope;
        return Located(owner, path, () => _evaluator.Evaluate(_rules.Expression(owner, path), effective));
    }

    /// <summary>Runs rule work, turning a failure into one that names the definition, file and path.</summary>
    private static T Located<T>(Definition owner, string path, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception exception) when (exception is ExpressionException or OverflowException)
        {
            string message = exception is OverflowException ? "A result is too large to be a number." : exception.Message;
            throw new RuleFailure(new ModuleDiagnostic("combat.evaluate", message, owner.Module, owner.File, path));
        }
    }

    /// <summary>Re-evaluates the combat's defeated rule; a creature can fall or get back up. Returns whether it just fell.</summary>
    private bool CheckDefeated(Combatant combatant)
    {
        if (combatant.Escaped || Held)
        {
            return false;
        }

        bool died = DefeatedRule.MarkDeath(_rules, combatant.Creature, _combat, _evaluator);
        bool changed = Refell(combatant);
        if (died)
        {
            Record(new DeathFact(combatant.DisplayName, Revived: false), subject: combatant);
        }

        return changed && combatant.Defeated;
    }

    private bool Refell(Combatant combatant)
    {
        bool defeated = combatant.Character.Durable.Dead || Evaluate(_combat, "$.defeated", new Scope(combatant.Creature, null)).Boolean;
        if (defeated == combatant.Defeated)
        {
            return false;
        }

        combatant.Defeated = defeated;
        if (!TakesTurns(combatant))
        {
            StopCountingTurns(combatant);
        }

        UpdateDepths();
        Record(defeated ? new DefeatedFact(combatant.DisplayName) : new ReturnedFact(combatant.DisplayName), subject: combatant);
        return true;
    }

    /// <summary>Whether the caster's tracks can pay every cost of the spell.</summary>
    private IReadOnlyDictionary<string, decimal> SpellCostValues(Combatant caster, Definition spell)
    {
        RustyTales.Core.Domains.SpellPowerBounds bounds = RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, caster.Creature, spell, _dice);
        int power = _activeSpell == spell ? _activeSpellPower : bounds.Default;
        int maxPower = _activeSpell == spell ? _activeSpellMaxPower : bounds.Max;
        return SpellCostValuesAt(caster, spell, power, maxPower);
    }

    private IReadOnlyDictionary<string, decimal> SpellCostValuesAt(Combatant caster, Definition spell, int power, int maxPower)
    {
        if (!spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            return new Dictionary<string, decimal>(StringComparer.Ordinal);
        }

        return cost.EnumerateObject().ToDictionary(
            entry => entry.Name,
            entry => Number(spell, $"$.cost.{entry.Name}", new Scope(caster.Creature, null, SpellPower: power, SpellMaxPower: maxPower, Spell: spell)),
            StringComparer.Ordinal);
    }

    private IReadOnlyDictionary<string, decimal>? PreviewSpellCostValuesAt(Combatant caster, Definition spell, int power, int maxPower)
    {
        if (!spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            return new Dictionary<string, decimal>(StringComparer.Ordinal);
        }

        Dictionary<string, decimal> values = new(StringComparer.Ordinal);
        foreach (JsonProperty entry in cost.EnumerateObject())
        {
            decimal? amount = PreviewNumber(spell, $"$.cost.{entry.Name}", new Scope(caster.Creature, null, SpellPower: power, SpellMaxPower: maxPower, Spell: spell));
            if (amount is not decimal known)
            {
                return null;
            }

            values[entry.Name] = known;
        }

        return values;
    }

    /// <summary>Whether the caster's tracks, named pools, and carried items can pay every cost of the spell.</summary>
    private bool SpellAffordable(
        Combatant caster,
        Definition spell,
        IReadOnlyDictionary<string, decimal>? committedCosts = null,
        IReadOnlyDictionary<string, decimal>? committedPoolCosts = null)
    {
        RustyTales.Core.Domains.SpellPowerBounds bounds = RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, caster.Creature, spell, null);
        int power = _activeSpell == spell ? _activeSpellPower : bounds.Default;
        int maxPower = _activeSpell == spell ? _activeSpellMaxPower : bounds.Max;
        return SpellAffordableAt(caster, spell, power, maxPower, committedCosts, committedPoolCosts);
    }

    private bool SpellAffordableAt(
        Combatant caster,
        Definition spell,
        int power,
        int maxPower,
        IReadOnlyDictionary<string, decimal>? committedCosts = null,
        IReadOnlyDictionary<string, decimal>? committedPoolCosts = null,
        bool ignoreKnown = false)
    {
        if (!ignoreKnown && RustyTales.Core.Domains.SpellAccess.LevelProblem(_rules, caster.Name, caster.Creature, spell) is not null)
        {
            return false;
        }

        if (!RustyTales.Core.Domains.SpellItemCosts.CanPayCombat(_rules, caster, _sides[caster.Side].Members, spell, out _))
        {
            return false;
        }

        IReadOnlyDictionary<string, decimal> poolCosts = committedPoolCosts
            ?? RustyTales.Core.Domains.SpellPower.EvaluatePoolCosts(_rules, caster.Creature, spell, power, maxPower, null);
        if (!RustyTales.Core.Domains.SpellPower.CanPayPools(caster.Creature, caster.DisplayName, spell, poolCosts, out _))
        {
            return false;
        }

        if (!spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            return true;
        }

        IReadOnlyDictionary<string, decimal> costs = committedCosts ?? SpellCostValuesAt(caster, spell, power, maxPower);
        return cost.EnumerateObject().All(entry =>
        {
            Definition track = _rules.Reference(spell, $"$.cost.{entry.Name}");
            return _evaluator.TrackCurrent(caster.Creature, track) >= costs[entry.Name];
        });
    }

    /// <summary>
    /// Commits the selected spell's price (tracks and named resource pools)
    /// exactly once for the chosen power level. Random prices are evaluated
    /// only here, after the command has passed action and target validation.
    /// If the committed price cannot be paid, a newly committed default quote
    /// is retained on the pending choice without overwriting a quote committed
    /// for another power level.
    /// </summary>
    private bool TryCommitSpellCosts(
        Combatant actor,
        UseOption use,
        CombatActionChoice choice,
        int chosenPower,
        int maxPower,
        out CombatActionChoice committedChoice,
        out IReadOnlyDictionary<string, decimal>? committedCosts,
        out IReadOnlyDictionary<string, decimal>? committedPoolCosts,
        out string? reason,
        out bool newlyCommitted,
        out bool consumedRandomness)
    {
        committedChoice = choice;
        CombatSpellQuote? savedQuote = null;
        bool hasSavedQuote = choice.SpellQuotes?.TryGetValue(chosenPower, out savedQuote) == true && savedQuote is not null;
        bool reuseLegacyDefault = !hasSavedQuote
            && (choice.CommittedSpellPower is int savedPower
                ? savedPower == chosenPower
                : choice.PowerDefault is null || choice.PowerDefault == chosenPower);
        committedCosts = hasSavedQuote ? savedQuote!.TrackCosts : (reuseLegacyDefault ? choice.SpellCosts : null);
        committedPoolCosts = hasSavedQuote ? savedQuote!.PoolCosts : (reuseLegacyDefault ? choice.SpellPoolCosts : null);
        reason = null;
        newlyCommitted = false;
        long randomBefore = _dice.NextRandomKey;
        int rollsBefore = _dice.Rolls.Count;

        bool hadQuote = hasSavedQuote || (reuseLegacyDefault && choice.SpellCosts is not null && choice.SpellPoolCosts is not null);
        bool affordable = TryResolveSpellCosts(
            actor,
            use,
            chosenPower,
            maxPower,
            committedCosts,
            committedPoolCosts,
            out committedCosts,
            out committedPoolCosts,
            out reason);
        consumedRandomness = _dice.NextRandomKey != randomBefore || _dice.Rolls.Count != rollsBefore;
        if (!hadQuote && committedCosts is not null && committedPoolCosts is not null && (affordable || consumedRandomness))
        {
            Dictionary<int, CombatSpellQuote> quotes = choice.SpellQuotes is not null
                ? new Dictionary<int, CombatSpellQuote>(choice.SpellQuotes)
                : new Dictionary<int, CombatSpellQuote>();
            quotes[chosenPower] = new CombatSpellQuote(committedCosts, committedPoolCosts);
            bool updateLegacySlot = choice.CommittedSpellPower is null || choice.CommittedSpellPower == chosenPower;
            committedChoice = choice with
            {
                SpellQuotes = quotes,
                SpellCosts = updateLegacySlot ? committedCosts : choice.SpellCosts,
                SpellPoolCosts = updateLegacySlot ? committedPoolCosts : choice.SpellPoolCosts,
                CommittedSpellPower = updateLegacySlot ? chosenPower : choice.CommittedSpellPower,
            };
            ReplacePendingActionChoice(committedChoice);
            newlyCommitted = true;
        }

        return affordable;
    }

    private bool TryResolveSpellCosts(
        Combatant actor,
        UseOption use,
        int chosenPower,
        int maxPower,
        IReadOnlyDictionary<string, decimal>? offeredCosts,
        IReadOnlyDictionary<string, decimal>? offeredPoolCosts,
        out IReadOnlyDictionary<string, decimal>? committedCosts,
        out IReadOnlyDictionary<string, decimal>? committedPoolCosts,
        out string? reason)
    {
        committedCosts = offeredCosts;
        committedPoolCosts = offeredPoolCosts;
        reason = null;

        if (PricedSpellOf(use) is not Definition spell || actor.CastsLeft.ContainsKey(spell))
        {
            return true;
        }

        if (committedCosts is null)
        {
            try
            {
                committedCosts = SpellCostValuesAt(actor, spell, chosenPower, maxPower);
            }
            catch (RuleFailure)
            {
                reason = $"{actor.Name} cannot cast {use.Name}.";
                return false;
            }
        }

        if (committedPoolCosts is null)
        {
            try
            {
                committedPoolCosts = RustyTales.Core.Domains.SpellPower.EvaluatePoolCosts(_rules, actor.Creature, spell, chosenPower, maxPower, _dice);
            }
            catch (RuleFailure)
            {
                reason = $"{actor.Name} cannot cast {use.Name}.";
                return false;
            }
        }

        try
        {
            if (!SpellAffordableAt(
                actor,
                spell,
                chosenPower,
                maxPower,
                committedCosts,
                committedPoolCosts,
                ignoreKnown: use.DeviceSpell is not null && use.DeviceIgnoreKnown))
            {
                reason = CommittedSpellCostReason(actor, use, spell, committedCosts, committedPoolCosts);
                return false;
            }
        }
        catch (RuleFailure)
        {
            // The quote may already have consumed random values. The caller
            // records that changed state instead of returning a false refusal.
            reason = $"{actor.Name} cannot cast {use.Name}; its committed price could not be evaluated.";
            return false;
        }

        return true;
    }

    private string CommittedSpellCostReason(
        Combatant actor,
        UseOption use,
        Definition spell,
        IReadOnlyDictionary<string, decimal> committedCosts,
        IReadOnlyDictionary<string, decimal>? committedPoolCosts = null)
    {
        if (!(use.DeviceSpell is not null && use.DeviceIgnoreKnown)
            && RustyTales.Core.Domains.SpellAccess.LevelProblem(_rules, actor.Name, actor.Creature, spell) is string levelReason)
        {
            return levelReason;
        }

        if (!RustyTales.Core.Domains.SpellItemCosts.CanPayCombat(_rules, actor, _sides[actor.Side].Members, spell, out string? itemReason))
        {
            return itemReason!;
        }

        IReadOnlyDictionary<string, decimal> poolCosts = committedPoolCosts
            ?? RustyTales.Core.Domains.SpellPower.EvaluatePoolCosts(
                _rules,
                actor.Creature,
                spell,
                _activeSpell == spell ? _activeSpellPower : RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, actor.Creature, spell, null).Default,
                _activeSpell == spell ? _activeSpellMaxPower : RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, actor.Creature, spell, null).Max,
                null);
        if (!RustyTales.Core.Domains.SpellPower.CanPayPools(actor.Creature, actor.DisplayName, spell, poolCosts, out string? poolReason))
        {
            return poolReason!;
        }

        List<string> amounts = [];
        foreach ((string trackId, decimal amount) in committedCosts)
        {
            Definition track = _rules.Reference(spell, $"$.cost.{trackId}");
            decimal current = _evaluator.TrackCurrent(actor.Creature, track);
            amounts.Add($"{amount.ToString(CultureInfo.InvariantCulture)} {trackId} (has {current.ToString(CultureInfo.InvariantCulture)})");
        }

        return $"{actor.Name} cannot cast {use.Name} at its committed price ({string.Join(", ", amounts)}).";
    }

    private void ReplacePendingActionChoice(CombatActionChoice choice)
    {
        if (_pendingDecision is null)
        {
            return;
        }

        int index = _pendingDecision.Actions.ToList().FindIndex(action => action.Id == choice.Id);
        if (index < 0)
        {
            return;
        }

        List<CombatActionChoice> actions = _pendingDecision.Actions.ToList();
        actions[index] = choice;
        _pendingDecision = _pendingDecision with { Actions = actions };
    }

    private void RemovePendingActionChoice(string actionId)
    {
        if (_pendingDecision is null)
        {
            return;
        }

        List<CombatActionChoice> actions = _pendingDecision.Actions
            .Where(action => action.Id != actionId)
            .ToList();
        _pendingDecision = _pendingDecision with
        {
            Actions = actions,
            Moves = actions.SelectMany(action => action.Moves).Distinct().ToList(),
        };
    }

    /// <summary>Spends the already evaluated spell cost from the caster's tracks, named pools, and required casting items.</summary>
    private void PaySpell(
        Combatant caster,
        Definition spell,
        IReadOnlyDictionary<string, decimal>? committedCosts = null,
        IReadOnlyDictionary<string, decimal>? committedPoolCosts = null)
    {
        foreach ((Combatant owner, CombatItem item, int count) in RustyTales.Core.Domains.SpellItemCosts.CombatItemsFor(_rules, caster, _sides[caster.Side].Members, spell))
        {
            if (count < item.Copy.Count)
            {
                UpdateItem(owner, item, item.Copy.WithCount(item.Copy.Count - count));
            }
            else
            {
                RemoveItem(owner, item);
            }
        }

        IReadOnlyDictionary<string, decimal> poolCosts = committedPoolCosts
            ?? RustyTales.Core.Domains.SpellPower.EvaluatePoolCosts(
                _rules,
                caster.Creature,
                spell,
                _activeSpell == spell ? _activeSpellPower : RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, caster.Creature, spell, _dice).Default,
                _activeSpell == spell ? _activeSpellMaxPower : RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, caster.Creature, spell, _dice).Max,
                _dice);
        RustyTales.Core.Domains.SpellPower.SpendPools(caster.Creature, poolCosts);

        if (!spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            return;
        }

        IReadOnlyDictionary<string, decimal> costs = committedCosts ?? SpellCostValues(caster, spell);
        foreach (JsonProperty entry in cost.EnumerateObject())
        {
            Definition track = _rules.Reference(spell, $"$.cost.{entry.Name}");
            decimal amount = costs[entry.Name];
            TrackValue value = caster.Creature.Track(track.Id);
            value.Current = _evaluator.TrackCurrent(caster.Creature, track) - amount;
            Record(new SpentFact(caster.DisplayName, track, amount, value.Current.Value), subject: caster);
        }
    }

    private bool Affordable(Combatant actor, Definition action)
    {
        return action.Json.GetProperty("cost").EnumerateObject()
            .All(cost => actor.Budget.TryGetValue(cost.Name, out int left) && left >= cost.Value.GetInt32());
    }

    private static void Spend(Combatant actor, Definition action)
    {
        foreach (JsonProperty cost in action.Json.GetProperty("cost").EnumerateObject())
        {
            actor.Budget[cost.Name] -= cost.Value.GetInt32();
        }
    }

    private int StandingSides()
    {
        HashSet<int> standing = [];
        for (int sideIndex = 0; sideIndex < _sides.Count; sideIndex++)
        {
            foreach (Combatant member in _sides[sideIndex].Members)
            {
                if (member.Defeated)
                {
                    continue;
                }

                // Temporary charm keeps the combatant's original side standing so combat
                // doesn't prematurely end before the charm expires; permanent mind control
                // counts under its new side.
                int effective = member.SideOverrideRounds is not null && member.OriginalSide >= 0
                    ? member.OriginalSide
                    : member.Side;
                standing.Add(effective);
            }
        }

        return standing.Count;
    }

    private int? Winner()
    {
        if (_surrenderedSide is int surSide)
        {
            return _sides.Count == 2 ? 1 - surSide : null;
        }

        HashSet<int> standing = [];
        for (int sideIndex = 0; sideIndex < _sides.Count; sideIndex++)
        {
            foreach (Combatant member in _sides[sideIndex].Members)
            {
                if (member.Defeated)
                {
                    continue;
                }

                int effective = member.SideOverrideRounds is not null && member.OriginalSide >= 0
                    ? member.OriginalSide
                    : member.Side;
                standing.Add(effective);
            }
        }

        return standing.Count == 1 ? standing.First() : null;
    }

    private void Record(
        CombatFact fact,
        int? rollsBefore = null,
        Combatant? subject = null,
        IEnumerable<Combatant>? targets = null,
        IReadOnlyList<DiceRoll>? committedRolls = null)
    {
        if (subject is not null || targets is not null)
        {
            fact = fact with
            {
                SubjectIds = subject is null ? fact.SubjectIds : [subject.Id],
                TargetIds = targets is null ? fact.TargetIds : targets.Select(target => target.Id).ToList(),
            };
        }

        if (committedRolls is not null)
        {
            fact = fact with { Rolls = [.. committedRolls, .._dice.Rolls.Skip(rollsBefore ?? _dice.Rolls.Count)] };
        }
        else if (rollsBefore is int before && _dice.Rolls.Count > before)
        {
            fact = fact with { Rolls = _dice.Rolls.Skip(before).ToList() };
        }

        _facts.Add(fact);
    }
}
