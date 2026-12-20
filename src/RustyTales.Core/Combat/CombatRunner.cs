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
    IReadOnlyList<string>? TriggerEventIds = null);

/// <summary>Optional encounter-specific starting positions, surprise override, anti-magic zone flag, and campaign variable scope.</summary>
public sealed record CombatSetup(
    IReadOnlyList<Cell?> Starts,
    int? SurprisedSide = null,
    decimal SurpriseRounds = 1,
    bool AntiMagic = false,
    Scope? CampaignScope = null);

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
    private readonly HashSet<int> _firedTriggers = [];
    private readonly List<Cell> _openedCells = [];
    private readonly List<CombatTriggerVariable> _triggerVariableChanges = [];
    private readonly List<string> _triggerEventIds = [];
    private Combatant? _turn;
    private PendingDamage? _pendingDamage;
    private bool _combatInitialized;
    private int _summonSequence;
    /// <summary>How many reactions are resolving: 0 on a turn, 1 in a reaction, 2 in a counter-reaction.</summary>
    private int _reactions;
    private Definition? _activeSpell;
    private int _activeSpellPower = 1;
    private int _activeSpellMaxPower = 1;

    private sealed class PendingDamage(Combatant target, Combatant source, decimal amount)
    {
        public Combatant Target { get; } = target;

        public Combatant Source { get; } = source;

        public decimal Amount { get; set; } = amount;
    }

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
        _field = CombatField.Of(rules, combat, encounter, projected?.Terrain, projected?.Tilemap);
        if (initialize)
        {
            InitializeMembers();
        }
        else
        {
            EnsureCommonActions();
        }

        AssignStableIds();
        InitializeBehaviorController();
    }

    private void InitializeMembers()
    {
        HashSet<Cell> occupied = [];
        for (int side = 0; side < _sides.Count; side++)
        {
            Cell? anchor = _setup is not null && _setup.Starts.Count > side ? _setup.Starts[side] : null;
            IReadOnlyList<Cell>? cells = _field?.Deploy(side, _sides[side].Members.Count, anchor, occupied);
            for (int index = 0; index < _sides[side].Members.Count; index++)
            {
                Combatant member = _sides[side].Members[index];
                StartCombatTracks(member);
                member.BindContextCombatSpells(_rules, _combat);
                // Actions every creature in these fights has come after its own.
                member.Uses.AddRange(Combatant.ReadUses(_rules, _combat, "$.actions", member.Creature.Equipment)
                    .Where(common => !member.Uses.Any(own => own.Action == common.Action && own.Name == common.Name)));
                member.Side = side;
                member.Creature.Position = cells?[index];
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
    /// further group of monsters starts a line of its own. Without boards everyone is on row 1.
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
                member.BindContextCombatSpells(_rules, _combat);
                member.Uses.AddRange(Combatant.ReadUses(_rules, _combat, "$.actions", member.Creature.Equipment)
                    .Where(common => !member.Uses.Any(own => own.Action == common.Action && own.Name == common.Name)));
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

        if (ShouldSuspendInitiative(last, candidates))
        {
            return null;
        }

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
        bool highestFirst = _combat.Json.GetProperty("initiative_order").GetString() == "highest-first";
        List<(decimal Value, int Index, List<Combatant> Group)> groups = [];
        if (_combat.Json.GetProperty("initiative_by").GetString() == "side")
        {
            for (int side = 0; side < _sides.Count; side++)
            {
                List<Combatant> standing = _sides[side].Members.Where(member => !member.Defeated).ToList();
                if (standing.Count > 0)
                {
                    groups.Add((RollInitiative(standing[0], _sides[side].Name), side, standing));
                }
            }
        }
        else
        {
            int index = 0;
            foreach (Combatant combatant in Everyone.Where(member => !member.Defeated))
            {
                groups.Add((RollInitiative(combatant, combatant.DisplayName, combatant), index, [combatant]));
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

    /// <summary>
    /// Lets <paramref name="reactor"/> react to <paramref name="source"/>: the
    /// first of its reactions to the trigger that it can afford, that
    /// <paramref name="fits"/> and whose "when" holds. A creature out of the
    /// fight, or one a condition stops acting, doesn't react. During a
    /// reaction only counter-reactions can be taken, and nothing reacts to a
    /// counter-reaction.
    /// </summary>
    private void React(string trigger, Combatant reactor, Combatant source, Func<Definition, bool>? fits = null, bool physical = false, bool attack = false)
    {
        if (_reactions > 1 || reactor.Defeated || reactor == source
            || reactor.Creature.Conditions.Any(condition => condition.Json.TryGetProperty("prevents_actions", out JsonElement prevents) && prevents.GetBoolean()))
        {
            return;
        }

        List<(Definition Reaction, UseOption Use)> legal = reactor.Reactions
            .Where(entry => ReactionFits(trigger, reactor, source, entry.Reaction, fits, physical, attack))
            .ToList();
        if (legal.Count > 0 && reactor.Controller == CombatControlMode.Manual)
        {
            SuspendReaction(trigger, reactor, source, legal, physical, attack);
            return;
        }

        foreach ((Definition reaction, UseOption use) in legal)
        {
            Spend(reactor, reaction);
            Record(new ReactionFact(reactor.DisplayName, reaction.Name, source.DisplayName), subject: reactor, targets: [source]);
            _reactions++;
            try
            {
                Act(reactor, use, [use.Action.Json.GetProperty("target").GetString() == "self" ? reactor : source]);
            }
            finally
            {
                _reactions--;
            }

            return;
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
        foreach (Definition condition in downed.Creature.Conditions.ToList())
        {
            if (condition.Json.TryGetProperty("each_turn", out JsonElement operations))
            {
                RunOperations(condition, operations, "$.each_turn", ConditionScope(downed, condition), downed, null);
            }
        }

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

        foreach (Definition condition in combatant.Creature.Conditions.ToList())
        {
            if ((downed || !combatant.Defeated) && condition.Json.TryGetProperty("end_of_turn", out JsonElement operations))
            {
                RunOperations(condition, operations, "$.end_of_turn", ConditionScope(combatant, condition), combatant, null);
            }
        }

        if (!downed && !combatant.Defeated)
        {
            TriggerCellFieldsOnTurnEnd(combatant);
        }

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
            if (entry.Expiry.Kind != Conditions.ConditionExpiryKind.Rounds)
            {
                continue;
            }

            Definition condition = entry.Condition;
            bool endsAtStart = condition.Json.TryGetProperty("rounds_end", out JsonElement end) && end.GetString() == "turn_start";
            if (endsAtStart != atStart || (!atStart && combatant.AppliedThisTurn.Contains(condition)))
            {
                continue;
            }

            decimal left = entry.Expiry.DecimalValue - 1;
            if (left > 0)
            {
                entry.Expiry = Conditions.ConditionExpiry.Rounds(left);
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

            if (targets.Count == 0)
            {
                continue;
            }

            int? portionCount = null;
            if (use.Action.Json.TryGetProperty("portions", out _))
            {
                portionCount = PreviewPortionCount(actor, use);
                if (portionCount is null)
                {
                    continue;
                }
            }

            if (use.Action.Json.TryGetProperty("swings", out _))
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
        List<Combatant> enemies = Everyone.Where(member => !member.Defeated && member.Side != actor.Side).ToList();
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
        // Act evaluates its committed cap. Reducing an ordinary enemy/ally
        // action to one here would make automatic max_targets actions silently
        // affect one target even when the authored cap is larger.
        if (kind is "self" or "all_enemies" or "all_allies" || HasMaximumTargets(action) || candidates.Count == 0)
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
        bool itemAlreadyPaid = false)
    {
        Definition action = use.Action;
        if (selectedTargets is not null)
        {
            targets = selectedTargets.ToList();
        }

        Definition? itemDef = use.Item
            ?? (use.FromItem is string fromKind
                ? actor.Creature.Equipment.FirstOrDefault(item => item.Json.TryGetProperty("kind", out JsonElement kindEl) && kindEl.GetString() == fromKind)
                : null);
        if (action.Json.TryGetProperty("max_targets", out _))
        {
            // Pay non-item costs BEFORE evaluating max_targets so automatic and behavior turns match
            // manual and scheduled target caps while keeping item.use in charge of item consumption (R12010-14).
            if (committedMaxTargets is null && !alreadyPaid)
            {
                PayUse(actor, use, committedSpellCosts, committedSpellPoolCosts, payItem: false);
                alreadyPaid = true;
            }

            int before = rollsBefore ?? _dice.Rolls.Count;
            decimal most = committedMaxTargets is int committed
                ? committed
                : Number(action, "$.max_targets", new Scope(actor.Creature, null, use.Parameters, Item: use.ItemCopy));
            IEnumerable<Combatant> ranked = selectedTargets is null && action.Json.TryGetProperty("prefer", out _)
                ? targets.OrderByDescending(target => Number(action, "$.prefer", new Scope(actor.Creature, target.Creature, use.Parameters, Item: use.ItemCopy)))
                : targets;
            targets = ranked.Take((int)Math.Clamp(decimal.Floor(most), 0, targets.Count)).ToList();
            Record(new ActionFact(actor.DisplayName, use.Name, string.Join(", ", targets.Select(target => target.DisplayName)), use.Action, use.Spell, itemDef), before, actor, targets, committedRolls);
        }
        else
        {
            Record(new ActionFact(actor.DisplayName, use.Name, string.Join(", ", targets.Select(target => target.DisplayName)), use.Action, use.Spell, itemDef), subject: actor, targets: targets);
        }

        if (AskCombatOrderHook("commit", actor, use.Action.QualifiedId, use.Name, targets.Select(t => t.Id).ToList()))
        {
            return;
        }

        // Ask item.use hook BEFORE default item consumption so a hook can roll checks,
        // update live combat copy count/charges via q.place, and own custom success/failure
        // costs without default PayItemUse pre-spending the copy (R12010-1 & R12010-12).
        if (AskItemUseHook(actor, use, targets))
        {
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

        Definition? effectiveSpell = use.Spell ?? use.DeviceSpell;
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
                Sdk.SpellCombatCastAnswer? combatCastAnswer = _rules.Domains.Ask(
                    Sdk.RpgHooks.SpellCombatCast,
                    hookCtx,
                    new Sdk.SpellCombatCastQuery(
                        actor.DisplayName,
                        actor.Character?.EffectiveId ?? actor.Id,
                        castSpell.QualifiedId,
                        castPower,
                        castMaxPower,
                        outcome.Succeeded,
                        outcome.Backfired,
                        targets.Select(t => t.Id).ToList(),
                        _round));
                PublishHookFacts(hookFacts);
                if (combatCastAnswer?.Handled == true)
                {
                    return;
                }
            }

            if (!outcome.Succeeded)
            {
                return;
            }
        }

        if (action.Json.TryGetProperty("portions", out _))
        {
            Divide(actor, use, targets.FirstOrDefault(), selectedTargets, committedPortions);
            return;
        }

        if (action.Json.TryGetProperty("swings", out _))
        {
            ResolveSwings(actor, use, targets.FirstOrDefault());
            return;
        }

        for (int targetIndex = 0; targetIndex < targets.Count; targetIndex++)
        {
            Combatant target = targets[targetIndex];
            if (target.Defeated && target != actor && action.Json.GetProperty("target").GetString() != "fallen_ally")
            {
                continue;
            }

            SetActionTargetContinuation(actor, use, targets, targetIndex, alreadyPaid);
            if (!Resolve(actor, use, target))
            {
                return;
            }
        }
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

    private bool AskItemUseHook(Combatant actor, UseOption use, IReadOnlyList<Combatant> targets)
    {
        if (use.Item is not Definition usedItem || _hookContext is null)
        {
            return false;
        }

        CombatItemCopy? combatCopy = use.ItemKey is string itemKey
            ? actor.Items.FirstOrDefault(i => i.Key == itemKey)
            : null;
        ItemCopy? itemStateCopy = combatCopy?.Copy ?? use.ItemCopy;
        List<RustyTales.Kernel.Facts.PlayFact> hookFacts = [];
        Sdk.DomainContext hookCtx = _hookContext(hookFacts);
        Sdk.ItemUseAnswer? itemUseAnswer = _rules.Domains.Ask(
            Sdk.RpgHooks.ItemUse,
            hookCtx,
            new Sdk.ItemUseQuery(
                "combat",
                actor.DisplayName,
                actor.Character?.EffectiveId ?? actor.Id,
                targets.FirstOrDefault()?.Id ?? string.Empty,
                usedItem.QualifiedId,
                use.ItemKey is string rawItemKey ? $"combat:{actor.Id}:{rawItemKey}" : string.Empty,
                itemStateCopy?.Charges ?? -1,
                itemStateCopy?.Count ?? 1,
                itemStateCopy?.Level ?? 0,
                itemStateCopy?.Identified ?? true,
                itemStateCopy?.Cursed ?? false,
                _activeSpellPower,
                itemStateCopy?.State ?? new Dictionary<string, Value>(StringComparer.Ordinal)));
        PublishHookFacts(hookFacts);
        return itemUseAnswer?.Handled == true;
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
        if (use.ItemKey is string key)
        {
            int chargesToSpend = use.Item is not null && use.DeviceSpell is not null
                ? ItemProperties.DeviceSpellChargesPerCast(use.Item)
                : 1;
            ConsumeCombatItem(actor, key, chargesToSpend);
        }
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

        if (actor.Character is Character character)
        {
            return RustyTales.Core.Domains.SpellAccess.EffectiveCombatSpells(_rules, character, actor.Items).Contains(devSpell);
        }

        return actor.Uses.Any(existing => existing.Spell == devSpell);
    }

    private RustyTales.Core.Domains.SpellPowerBounds ResolveUsePowerBounds(Combatant actor, UseOption use, DiceRoller? dice)
    {
        if (use.DeviceSpell is not null && use.Item is not null)
        {
            CombatItemCopy? liveCopy = use.ItemKey is string key
                ? actor.Items.FirstOrDefault(i => i.Key == key)
                : null;
            ItemCopy copy = liveCopy?.Copy ?? use.ItemCopy ?? ItemCopy.Default(use.Item);
            return ItemProperties.ResolveDevicePowerBounds(_rules, actor.Creature, copy, dice);
        }

        if (use.Spell is Definition spell)
        {
            return RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, actor.Creature, spell, dice);
        }

        return new RustyTales.Core.Domains.SpellPowerBounds(1, 1, 1, false);
    }

    /// <summary>Resolves a live combat item copy by combat key (<c>shared:N</c>, <c>pack:N</c>, <c>equip:N</c>, or <c>combat:&lt;actorId&gt;:&lt;key&gt;</c>).</summary>
    internal (Combatant Owner, CombatItemCopy Item)? FindLiveCombatItem(string placeKey, Combatant? preferred = null)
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
            && targetOwner.Items.FirstOrDefault(i => !i.Consumed && string.Equals(i.Key, itemKey, StringComparison.Ordinal)) is CombatItemCopy ownItem)
        {
            return (targetOwner, ownItem);
        }

        if (explicitOwner || (!itemKey.StartsWith("shared:", StringComparison.OrdinalIgnoreCase) && targetOwner is not null))
        {
            return null;
        }

        foreach (Combatant member in Everyone)
        {
            if (member.Items.FirstOrDefault(i => !i.Consumed && string.Equals(i.Key, itemKey, StringComparison.Ordinal)) is CombatItemCopy found)
            {
                return (member, found);
            }
        }

        return null;
    }

    /// <summary>Applies an updated <see cref="ItemCopy"/> to a live combat item copy and refreshes uses.</summary>
    internal void UpdateLiveCombatItem(Combatant owner, CombatItemCopy combatCopy, ItemCopy updated)
    {
        combatCopy.Copy = updated;
        if ((updated.State.TryGetValue(ItemStates.Count, out Value countVal) && countVal.Number <= 0)
            || (updated.Charges is int remCharges && remCharges <= 0 && !ItemProperties.IsRechargeable(updated.Item)))
        {
            MarkCombatItemConsumed(owner, combatCopy);
            return;
        }

        RefreshUsesForItemChange(owner, combatCopy);
    }

    /// <summary>Marks a live combat item copy consumed (so it is removed when combat finishes) and refreshes uses.</summary>
    internal void MarkCombatItemConsumed(Combatant owner, CombatItemCopy combatCopy)
    {
        combatCopy.Consumed = true;
        if (combatCopy.IsEquipped)
        {
            owner.Creature.Equipment.Remove(combatCopy.Item);
        }

        RefreshUsesForItemChange(owner, combatCopy);
    }

    /// <summary>Finds a live combatant by stable combat ID, character stable ID, or display name.</summary>
    internal Combatant? CombatantById(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        return Everyone.FirstOrDefault(member =>
            string.Equals(member.Id, token, StringComparison.OrdinalIgnoreCase)
            || string.Equals(member.Character?.EffectiveId, token, StringComparison.OrdinalIgnoreCase)
            || string.Equals(member.Name, token, StringComparison.OrdinalIgnoreCase)
            || string.Equals(member.DisplayName, token, StringComparison.OrdinalIgnoreCase));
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
            Record(new CombatHookFact(fact.Kind, fact.Describe()));
        }
    }

    private void ConsumeCombatItem(Combatant actor, string key, int chargesToSpend = 1)
    {
        CombatItemCopy? copy = actor.Items.FirstOrDefault(item => item.Key == key);
        if (copy is null || copy.Consumed)
        {
            return;
        }

        Definition original = copy.Item;
        bool trackedUses = copy.Charges is not null || ItemProperties.DecayChance(original) is not null;
        int before = _dice.Rolls.Count;
        (ItemCopy? remaining, Definition? decayedTo) = ItemProperties.ConsumeOneUse(_rules, copy.ToItemCopy(), _dice, chargesToSpend);
        if (remaining is null)
        {
            copy.Copy = copy.Copy.WithCharges(0);
            copy.Consumed = true;
            if (copy.IsEquipped)
            {
                actor.Creature.Equipment.Remove(original);
            }

            RefreshUsesForItemChange(actor, copy);
            if (trackedUses)
            {
                Record(new CombatItemDecayFact(actor.DisplayName, original.Name, null), before, actor);
            }

            return;
        }

        copy.Copy = remaining;
        if (decayedTo is Definition replacement)
        {
            if (copy.IsEquipped)
            {
                int equipIndex = actor.Creature.Equipment.IndexOf(original);
                if (equipIndex >= 0)
                {
                    actor.Creature.Equipment.SetCopy(equipIndex, remaining);
                }
            }

            RefreshUsesForItemChange(actor, copy);
            Record(new CombatItemDecayFact(actor.DisplayName, original.Name, replacement.Name), before, actor);
        }
    }

    private void RefreshUsesForItemChange(Combatant actor, CombatItemCopy copy)
    {
        if (copy.IsSharedPack)
        {
            foreach (Combatant ally in _sides[actor.Side].Members)
            {
                ally.RefreshUsesAndReactions(_rules, _combat);
            }

            return;
        }

        actor.RefreshUsesAndReactions(_rules, _combat);
    }

    /// <summary>
    /// An action with portions (missiles, shared damage): its effect resolves
    /// once per portion, the first on the target it was taken against (a
    /// reaction's provoker, or the one chosen), each after that on the target
    /// it would choose now, so a target a portion felled passes its share to
    /// the next. It stops when no target is left or the actor falls.
    /// </summary>
    private void Divide(
        Combatant actor,
        UseOption use,
        Combatant? first,
        IReadOnlyList<Combatant>? selectedTargets = null,
        int? committedPortions = null)
    {
        int before = _dice.Rolls.Count;
        int count = committedPortions
            ?? PreviewPortionCount(actor, use)
            ?? 0;
        for (int portion = 1; portion <= count; portion++)
        {
            Combatant? chosen = selectedTargets is not null && selectedTargets.Count >= portion
                ? selectedTargets[portion - 1]
                : portion == 1 && first is not null && !first.Defeated ? first : Targets(actor, use).FirstOrDefault();
            if (chosen is not Combatant target)
            {
                return;
            }

            // A single portion is just the action; only several say where each goes.
            if (count > 1)
            {
                Record(new PortionFact(use.Name, portion, count, target.DisplayName), portion == 1 ? before : null, actor, [target]);
            }
            if (!Resolve(actor, use, target))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Resolves N sequential swings of <paramref name="use"/> against the SAME chosen <paramref name="target"/>,
    /// each with its own check, hit-location test, damage, and reactions. Stops immediately with a
    /// <see cref="SwingStoppedFact"/> if the target is defeated mid-sequence (or the actor falls).
    /// </summary>
    private void ResolveSwings(Combatant actor, UseOption use, Combatant? target)
    {
        if (target is null)
        {
            return;
        }

        int count = (int)Math.Clamp(
            decimal.Floor(Number(use.Action, "$.swings", new Scope(actor.Creature, target.Creature, use.Parameters, Item: use.ItemCopy))),
            0,
            int.MaxValue);
        string targetKind = use.Action.Json.GetProperty("target").GetString()!;
        for (int swing = 1; swing <= count; swing++)
        {
            if (target.Defeated && target != actor && targetKind != "fallen_ally")
            {
                Record(
                    new SwingStoppedFact(actor.DisplayName, use.Name, swing, count, target.DisplayName, "target defeated"),
                    subject: actor,
                    targets: [target]);
                return;
            }

            if (count > 1)
            {
                Record(new SwingFact(actor.DisplayName, use.Name, swing, count, target.DisplayName), subject: actor, targets: [target]);
            }

            if (!Resolve(actor, use, target))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Resolves the action against one target: its reaction first, then the check, optional hit-location roll/check/branches, and operations. Returns false if the actor fell to a reaction.
    /// Every blow starts here (each target, each portion, each swing, each target left after an interrupt), so a blow cast through
    /// the boards is cast here, against the board as it stands now: it lands on whoever stands in the way.
    /// </summary>
    private bool Resolve(Combatant actor, UseOption use, Combatant target)
    {
        Definition action = use.Action;
        if (Casts(action) && target.Side != actor.Side && LandsOn(actor, target) is Combatant struck && struck != target)
        {
            Record(new BlowLandsFact(actor.DisplayName, use.Name, target.DisplayName, struck.DisplayName), subject: actor, targets: [struck]);
            target = struck;
        }

        BeginActionContinuation(actor, use, target);
        try
        {
            // An enemy it targets may interrupt first; it may not survive to act.
            if (target != actor && target.Side != actor.Side)
            {
                React("targeted", target, actor);
                if (actor.Defeated)
                {
                    return false;
                }
            }

            Scope scope = new(actor.Creature, target.Creature, use.Parameters, Item: use.ItemCopy);
            CheckResult? primaryResult = null;
            if (action.Json.TryGetProperty("check", out _))
            {
                decimal extra = action.Json.TryGetProperty("check_bonus", out _) ? Number(action, "$.check_bonus", scope) : 0;
                decimal targetExtra = action.Json.TryGetProperty("check_target_bonus", out _) ? Number(action, "$.check_target_bonus", scope) : 0;
                primaryResult = MakeCheck(
                    _rules.Reference(action, "$.check"),
                    actor,
                    target,
                    extra,
                    new CheckOperationContext(action, "$.check", scope, actor, target, null, IsOperation: false),
                    targetExtra);
            }

            HitLocationResult? hitLoc = TryRollHitLocation(action, actor, target, primaryResult);
            if (hitLoc is not null)
            {
                scope = scope with { Hit = hitLoc };
            }

            if (primaryResult is not null
                && action.Json.TryGetProperty("outcomes", out JsonElement outcomes)
                && outcomes.TryGetProperty(primaryResult.Tier, out JsonElement operations))
            {
                RunOperations(action, operations, $"$.outcomes.{primaryResult.Tier}", scope with { Check = primaryResult }, actor, target);
            }

            // Post-hit location damage/penetration check & location-based damage branches!
            bool runLocationBranch = hitLoc is not null || (!action.Json.TryGetProperty("check", out _) || primaryResult?.Success == true);
            CheckResult? locCheckResult = null;
            if (hitLoc is not null
                && action.Json.TryGetProperty("hit_location", out JsonElement hlEl)
                && hlEl.TryGetProperty("check", out _))
            {
                decimal locExtra = hlEl.TryGetProperty("check_bonus", out _) ? Number(action, "$.hit_location.check_bonus", scope) : 0;
                decimal locTargetExtra = hlEl.TryGetProperty("check_target_bonus", out _) ? Number(action, "$.hit_location.check_target_bonus", scope) : 0;
                locCheckResult = MakeCheck(
                    _rules.Reference(action, "$.hit_location.check"),
                    actor,
                    target,
                    locExtra,
                    new CheckOperationContext(action, "$.hit_location.check", scope, actor, target, null, IsOperation: false),
                    locTargetExtra,
                    hitLoc);
                if (hlEl.TryGetProperty("outcomes", out JsonElement hlOutcomes)
                    && hlOutcomes.TryGetProperty(locCheckResult.Tier, out JsonElement hlOps))
                {
                    RunOperations(action, hlOps, $"$.hit_location.outcomes.{locCheckResult.Tier}", scope with { Check = locCheckResult, Outer = primaryResult }, actor, target);
                }

                runLocationBranch = locCheckResult.Success;
            }

            if (runLocationBranch && action.Json.TryGetProperty("location_outcomes", out JsonElement locBranches))
            {
                string? branchKey = hitLoc is not null && locBranches.TryGetProperty(hitLoc.Id, out _)
                    ? hitLoc.Id
                    : locBranches.TryGetProperty("default", out _) ? "default" : null;
                if (branchKey is not null)
                {
                    JsonElement branchOps = locBranches.GetProperty(branchKey);
                    Scope branchScope = locCheckResult is not null
                        ? scope with { Check = locCheckResult, Outer = primaryResult }
                        : scope with { Check = primaryResult };
                    RunOperations(action, branchOps, $"$.location_outcomes.{branchKey}", branchScope, actor, target);
                }
            }

            if (action.Json.TryGetProperty("always", out JsonElement always))
            {
                RunOperations(action, always, "$.always", scope, actor, target);
            }

            return true;
        }
        finally
        {
            EndActionContinuation();
        }
    }

    private HitLocationResult? TryRollHitLocation(Definition action, Combatant actor, Combatant target, CheckResult? primaryResult)
    {
        if (!_combat.Json.TryGetProperty("hit_locations", out JsonElement combatHl))
        {
            return null;
        }

        bool hasHlBlock = action.Json.TryGetProperty("hit_location", out JsonElement hlEl);
        bool hasLocOutcomes = action.Json.TryGetProperty("location_outcomes", out _);
        if (!hasHlBlock && !hasLocOutcomes)
        {
            return null;
        }

        if (hasHlBlock && hlEl.TryGetProperty("enabled", out JsonElement enabledEl) && !enabledEl.GetBoolean())
        {
            return null;
        }

        if (primaryResult is not null)
        {
            if (hasHlBlock && hlEl.TryGetProperty("when", out JsonElement whenEl))
            {
                bool matched = false;
                foreach (JsonElement t in whenEl.EnumerateArray())
                {
                    if (string.Equals(t.GetString(), primaryResult.Tier, StringComparison.Ordinal))
                    {
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    return null;
                }
            }
            else if (!primaryResult.Success)
            {
                return null;
            }
        }

        JsonElement locs = combatHl.GetProperty("locations");
        Scope weightScope = new(actor.Creature, target.Creature);
        List<(string Id, string Name, int Weight)> weighted = [];
        int totalWeight = 0;
        for (int i = 0; i < locs.GetArrayLength(); i++)
        {
            JsonElement loc = locs[i];
            int weight = (int)Math.Max(0, decimal.Floor(Number(_combat, $"$.hit_locations.locations[{i}].weight", weightScope)));
            if (weight <= 0)
            {
                continue;
            }

            weighted.Add((loc.GetProperty("id").GetString()!, loc.GetProperty("name").GetString()!, weight));
            totalWeight += weight;
        }

        if (totalWeight <= 0)
        {
            return null;
        }

        int before = _dice.Rolls.Count;
        int roll = (int)_dice.Roll(1, totalWeight);
        int cursor = 0;
        (string Id, string Name, int Weight) chosen = weighted[^1];
        foreach ((string Id, string Name, int Weight) entry in weighted)
        {
            cursor += entry.Weight;
            if (roll <= cursor)
            {
                chosen = entry;
                break;
            }
        }

        decimal defense = _evaluator.LocationDefense(target.Creature, _combat, chosen.Id);
        HitLocationResult result = new(chosen.Id, chosen.Name, defense);
        Record(new HitLocationFact(actor.DisplayName, target.DisplayName, chosen.Id, chosen.Name, defense), before, actor, [target]);
        return result;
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
        if (check.Json.TryGetProperty("skill", out JsonElement checkSkill))
        {
            RecordSkillPractice(by, checkSkill.GetString()!, result.Success);
        }

        return result;
    }

    private void RecordSkillPractice(Combatant by, string skill, bool succeeded)
    {
        if (by.Character is not Character character)
        {
            return;
        }

        int before = _dice.Rolls.Count;
        SkillImprovement? result = CharacterRules.PracticeSkill(_rules, character, skill, succeeded, _dice, []);
        if (result is { Improved: true, Amount: > 0 })
        {
            by.Creature.AdvancementBonuses[skill] = character.StatBonuses.GetValueOrDefault(skill);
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

    private void RunOperations(Definition owner, JsonElement operations, string path, Scope scope, Combatant actor, Combatant? target, Combatant? source = null)
    {
        OperationFrame? parent = _operationFrames.LastOrDefault();
        OperationFrame frame = new()
        {
            Owner = owner,
            Operations = operations,
            Path = path,
            Scope = scope,
            Actor = actor,
            Target = target ?? actor,
            Source = source,
            UseId = _actionContinuation is null ? parent?.UseId : UseId(_actionContinuation.Actor, _actionContinuation.Use),
            ActionId = _actionContinuation?.Use.Action.QualifiedId ?? parent?.ActionId,
        };
        _operationFrames.Add(frame);
        try
        {
            RunOperationFrame(frame, source);
        }
        finally
        {
            if (!_suspending && _operationFrames.Count > 0 && ReferenceEquals(_operationFrames[^1], frame))
            {
                RemoveOperationFrame(frame);
            }
        }
    }

    private void RunOperationFrame(OperationFrame frame, Combatant? source = null)
    {
        while (frame.Index < frame.Operations.GetArrayLength())
        {
            int index = frame.Index++;
            SyncOperationFrames();
            Run(
                frame.Owner,
                frame.Operations[index],
                $"{frame.Path}[{index}]",
                frame.Scope,
                frame.Actor,
                frame.Target,
                source ?? frame.Source);
        }

        SyncOperationFrames();
    }

    private void ResumeOperationFramesForAction(ActionContinuation action)
    {
        Definition? prevSpell = _activeSpell;
        int prevPower = _activeSpellPower;
        int prevMaxPower = _activeSpellMaxPower;
        if (action.Spell is not null)
        {
            _activeSpell = action.Spell;
            _activeSpellPower = action.SpellPower;
            _activeSpellMaxPower = action.SpellMaxPower;
        }

        try
        {
            ResumeOperationFrames(action.OperationFrameStart);
        }
        finally
        {
            _activeSpell = prevSpell;
            _activeSpellPower = prevPower;
            _activeSpellMaxPower = prevMaxPower;
        }
    }

    private void ResumeOperationFrames(int start)
    {
        if (start > _operationFrames.Count)
        {
            return;
        }

        while (_operationFrames.Count > start)
        {
            OperationFrame frame = _operationFrames[^1];
            try
            {
                RunOperationFrame(frame);
            }
            finally
            {
                if (!_suspending && _operationFrames.Count > 0 && ReferenceEquals(_operationFrames[^1], frame))
                {
                    RemoveOperationFrame(frame);
                }
            }
        }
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
            Escape(actor);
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
        int factsBefore = _facts.Count;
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

        bool fell = CheckDefeated(who);
        Combatant effectSource = source ?? actor;
        if (op == "damage" && who != effectSource && who.Side != effectSource.Side
            && _facts.Skip(factsBefore).OfType<DamageFact>().Any(damage => (damage.SubjectIds.Contains(who.Id) || damage.Who == who.DisplayName) && damage.Amount > 0))
        {
            React("damaged", who, effectSource);
        }

        // An enemy felled it: its allies still fighting may react against that enemy.
        if (fell && who.Side != effectSource.Side)
        {
            foreach (Combatant ally in Everyone.Where(member => member.Side == who.Side && member != who).ToList())
            {
                React("ally_defeated", ally, effectSource);
            }
        }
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
                (Combatant Owner, CombatItemCopy Item)? resolved = placeKey is not null
                    ? FindLiveCombatItem(placeKey, who)
                    : null;
                if (resolved is not (Combatant itemOwner, CombatItemCopy combatCopy))
                {
                    return false;
                }

                if (!combatCopy.Copy.Carries(stateKey))
                {
                    return false;
                }

                Scope itemScope = scope with { Item = combatCopy.Copy };
                Value nextValue = Evaluate(owner, $"{path}.value", itemScope);
                if (stateKey == ItemStates.Count && nextValue.Type == ExprType.Number && nextValue.Number <= 0m)
                {
                    MarkCombatItemConsumed(itemOwner, combatCopy);
                    return false;
                }

                if (stateKey == ItemStates.Charges && nextValue.Type == ExprType.Number && nextValue.Number <= 0m
                    && !ItemProperties.IsRechargeable(combatCopy.Item))
                {
                    combatCopy.Copy = combatCopy.Copy.WithCharges(0);
                    MarkCombatItemConsumed(itemOwner, combatCopy);
                    return false;
                }

                ItemCopy updatedCopy = combatCopy.Copy.With(stateKey, nextValue);
                UpdateLiveCombatItem(itemOwner, combatCopy, updatedCopy);
                return false;
            }
            case "damage":
            {
                Definition track = operation.TryGetProperty("track", out _) ? _rules.Reference(owner, $"{path}.track") : _track;
                string? damageType = operation.TryGetProperty("damage_type", out JsonElement typeElement) ? typeElement.GetString() : null;
                decimal amount = Math.Max(0, Number(owner, $"{path}.amount", scope));
                ApplyStandardCombatDamage(owner, path, scope, who, actor, source, track, damageType, amount, before);
                break;
            }

            case "heal":
            {
                Definition track = operation.TryGetProperty("track", out _) ? _rules.Reference(owner, $"{path}.track") : _track;
                decimal amount = Math.Max(0, Number(owner, $"{path}.amount", scope));
                decimal healed = TrackOperations.Heal(_evaluator, who.Creature, track, amount);
                Record(new HealFact(who.DisplayName, track, healed, who.Creature.Track(track.Id).Current!.Value), before, who);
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
                Conditions.ConditionExpiry? expiry = rounds is decimal timed
                    ? Conditions.ConditionExpiry.Rounds(timed)
                    : null;
                who.ActiveConditions.Apply(condition, expiry, boundValues, replaceValues: true, replaceExpiry: false);
                if (rounds is decimal)
                {
                    if (who == _turn)
                    {
                        who.AppliedThisTurn.Add(condition);
                    }
                }
                else
                {
                    who.ActiveConditions.ClearExpiry(condition, Conditions.ConditionExpiryKind.Rounds);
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
                if (_pendingDamage is not PendingDamage pending || pending.Target != who)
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
                if (delta != 0 && Characters.CharacterMutations.ApplyAlterStatToCreature(_rules, who.Creature, stat, delta, out decimal after, out decimal appliedDelta))
                {
                    if (appliedDelta != 0)
                    {
                        who.PendingStatDeltas[stat] = who.PendingStatDeltas.GetValueOrDefault(stat) + appliedDelta;
                    }

                    Record(new StatAlteredFact(who.DisplayName, stat, appliedDelta, after), before, actor, [who]);
                }

                break;
            }

            case "alter_level":
            {
                decimal raw = Number(owner, $"{path}.amount", scope);
                int delta = (int)decimal.Truncate(raw);
                int applied = Characters.CharacterMutations.ApplyAlterLevelToCreature(_rules, who.Creature, who.Character, delta, out int newLevel);
                if (applied != 0)
                {
                    who.PendingLevelDelta += applied;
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

                CombatItemCopy? stolen = who.Items.FirstOrDefault(item => !item.Consumed
                    && (!operation.TryGetProperty("item", out _) || item.Item == _rules.Reference(owner, $"{path}.item")));
                if (stolen is not null)
                {
                    stolen.Consumed = true;
                    actor.Items.Add(new CombatItemCopy
                    {
                        Key = $"stolen:{stolen.Key}:{_facts.Count}",
                        Copy = new Characters.ItemCopy(stolen.Copy.Item, stolen.Copy.State),
                        IsEquipped = false,
                        SlotIndex = -1,
                        IsSharedPack = true,
                    });
                    Record(new ItemTransferredFact(actor.DisplayName, who.DisplayName, stolen.DisplayName), before, actor, [who]);
                }

                break;
            }

            default:
            {
                Definition condition = _rules.Reference(owner, $"{path}.condition");
                if (who.ActiveConditions.Remove(condition))
                {
                    Record(new ConditionFact(who.DisplayName, condition.Name, false, null, condition), subject: who);
                }

                break;
            }
        }

        return true;
    }

    private void ApplySummon(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, int before)
    {
        Definition monster = _rules.Reference(owner, $"{path}.monster");
        string groupMode = operation.TryGetProperty("group", out JsonElement groupEl) ? groupEl.GetString()! : "same";
        string? unknownBase = Combatant.MonsterUnknownName(monster);
        bool identified = groupMode == "same" && actor.Creature.Monster == monster
            ? actor.Identified
            : unknownBase is null;
        string visibleMonsterName = identified ? monster.Name : (unknownBase ?? monster.Name);

        if (operation.TryGetProperty("chance", out _))
        {
            decimal chance = Number(owner, $"{path}.chance", scope);
            if (chance <= 0m || (chance < 1m && !_dice.Chance(chance)))
            {
                Record(new SummonFact(actor.DisplayName, visibleMonsterName, 0, []), before, actor);
                return;
            }
        }

        decimal rawCount = operation.TryGetProperty("count", out _) ? Number(owner, $"{path}.count", scope) : 1m;
        if (rawCount < 0m || rawCount != decimal.Truncate(rawCount) || rawCount > int.MaxValue)
        {
            throw new RuleFailure(new ModuleDiagnostic("combat.summon", $"Summon count came to {rawCount}; it must be a whole number >= 0.", owner.Module, owner.File, $"{path}.count"));
        }

        int count = (int)rawCount;
        if (count == 0)
        {
            Record(new SummonFact(actor.DisplayName, visibleMonsterName, 0, []), before, actor);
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

            string uniqueName = NextSummonName(monster.Name, usedNames);
            Combatant newbie = Combatant.FromMonster(_rules, monster, uniqueName, _evaluator);
            newbie.Id = $"s{actor.Side}:sum:{++_summonSequence}";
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
            newbie.Uses.AddRange(Combatant.ReadUses(_rules, _combat, "$.actions", newbie.Creature.Equipment)
                .Where(common => !newbie.Uses.Any(own => own.Action == common.Action && own.Name == common.Name)));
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

        Record(new SummonFact(actor.DisplayName, visibleMonsterName, spawned.Count, spawned.Select(member => member.DisplayName).ToList()), before, actor, spawned);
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
            string label = enemy.Creature.Monster?.Name ?? enemy.Name;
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
            new CheckOperationContext(owner, path, scope, actor, target, source, IsOperation: true));
        if (operation.GetProperty("outcomes").TryGetProperty(result.Tier, out JsonElement operations))
        {
            RunOperations(owner, operations, $"{path}.outcomes.{result.Tier}", scope with { Check = result, Outer = scope.Check }, actor, target, source);
        }
    }

    /// <summary>
    /// The move operation: the actor spends up to the distance in movement
    /// (1 a cell, or the terrain's cost) stepping toward its target along the
    /// cheapest way round obstacles, stopping once within its "within" (1 by
    /// default) and in sight, or away from it, each step to the open cell
    /// that most increases the distance, stopping once at least "beyond".
    /// Creatures still fighting and impassable terrain block cells. Without a
    /// field it does nothing.
    /// </summary>
    private void Move(Definition owner, JsonElement operation, string path, Scope scope, Combatant actor, Combatant? target)
    {
        if (_requestedPath is not null && !_requestedPathConsumed)
        {
            _requestedPathConsumed = true;
            MoveAlongExplicitPath(owner, operation, path, scope, actor, target, _requestedPath);
            return;
        }

        bool fleeing = operation.TryGetProperty("toward", out JsonElement way) && way.GetString() == "away"
            && operation.TryGetProperty("escape", out JsonElement leaves) && leaves.GetBoolean();
        if (_field is null && fleeing && target != actor)
        {
            // Without a field there is nowhere to run but away.
            Escape(actor);
            return;
        }

        if (_field is null || actor.Creature.Position is not Cell start || target?.Creature.Position is not Cell goal || target == actor)
        {
            return;
        }

        bool away = operation.TryGetProperty("toward", out JsonElement toward) && toward.GetString() == "away";
        decimal allowed = Number(owner, $"{path}.distance", scope);
        decimal within = operation.TryGetProperty("within", out _) ? Number(owner, $"{path}.within", scope) : 1;
        decimal? beyond = operation.TryGetProperty("beyond", out _) ? Number(owner, $"{path}.beyond", scope) : null;
        bool provokes = !operation.TryGetProperty("provokes", out JsonElement provoking) || provoking.GetBoolean();
        bool escape = away && operation.TryGetProperty("escape", out JsonElement escaping) && escaping.GetBoolean();
        HashSet<Cell> blocked = _field.Zones
            ? []
            : Everyone.Where(member => member != actor && !member.Defeated && member.Creature.Position is not null)
                .Select(member => member.Creature.Position!.Value)
                .ToHashSet();
        Dictionary<Cell, int>? toGoal = away ? null : CostsToReach(actor, start, goal, within, blocked);
        MovementContinuation movement = new()
        {
            Owner = owner,
            Path = path,
            Scope = scope,
            Actor = actor,
            Target = target ?? actor,
            Start = start,
            Here = start,
            Allowed = allowed,
            Within = within,
            Beyond = beyond,
            Away = away,
            Provokes = provokes,
            Escape = escape,
            Blocked = blocked,
            ToGoal = toGoal,
            Enemies = Everyone.Where(member => provokes && member.Side != actor.Side && !member.Defeated && member.Creature.Position is not null).ToList(),
        };
        ContinueMovement(movement);
    }

    /// <summary>
    /// Applies the path selected at the live decision boundary. The path has
    /// already passed the no-roll legal-choice check; this method spends no
    /// generic movement pool and only performs the authored operation's steps,
    /// terrain costs, reactions and escape rule.
    /// </summary>
    private void MoveAlongExplicitPath(
        Definition owner,
        JsonElement operation,
        string path,
        Scope scope,
        Combatant actor,
        Combatant? target,
        IReadOnlyList<Cell> selected)
    {
        if (_field is null || selected.Count == 0 || actor.Creature.Position is not Cell start)
        {
            return;
        }

        // Free destination moves target the actor itself (or null); target-bound moves require a positioned target.
        bool freeDestination = target is null || target == actor;
        if (!freeDestination && target!.Creature.Position is null)
        {
            return;
        }

        bool away = operation.TryGetProperty("toward", out JsonElement toward) && toward.GetString() == "away";
        decimal allowed = Number(owner, $"{path}.distance", scope);
        decimal within = operation.TryGetProperty("within", out _) ? Number(owner, $"{path}.within", scope) : 1;
        decimal? beyond = operation.TryGetProperty("beyond", out _) ? Number(owner, $"{path}.beyond", scope) : null;
        bool provokes = !operation.TryGetProperty("provokes", out JsonElement provoking) || provoking.GetBoolean();
        bool escape = away && operation.TryGetProperty("escape", out JsonElement escaping) && escaping.GetBoolean();
        HashSet<Cell> blocked = BlockedCellsForMove(actor);
        MovementContinuation movement = new()
        {
            Owner = owner,
            Path = path,
            Scope = scope,
            Actor = actor,
            Target = target ?? actor,
            Start = start,
            Here = start,
            Allowed = allowed,
            Within = within,
            Beyond = beyond,
            Away = away,
            Provokes = provokes,
            Escape = escape,
            Blocked = blocked,
            ToGoal = null,
            Enemies = Everyone.Where(member => provokes && member.Side != actor.Side && !member.Defeated && member.Creature.Position is not null).ToList(),
            Selected = selected,
            Explicit = true,
        };
        ContinueExplicitMovement(movement);
    }

    private HashSet<Cell> BlockedCellsForMove(Combatant actor)
    {
        return _field!.Zones
            ? []
            : Everyone.Where(member => member != actor && !member.Defeated && member.Creature.Position is not null)
                .Select(member => member.Creature.Position!.Value)
                .ToHashSet();
    }

    private bool MovementDestinationAllowedForCommit(Cell destination, Cell goal, decimal within, decimal? beyond, bool away)
    {
        if (_field!.Zones)
        {
            return away ? beyond is not decimal far || _field.Distance(destination, goal) >= far : _field.Distance(destination, goal) <= within;
        }

        if (away)
        {
            return beyond is not decimal far || _field.Distance(destination, goal) >= far;
        }

        return _field.Distance(destination, goal) <= within && _field.CanSee(destination, goal);
    }

    private bool IsEdge(Cell cell) => cell.X == 0 || cell.Y == 0 || cell.X == _field!.Width - 1 || cell.Y == _field.Height - 1;

    /// <summary>The creature leaves the fight, not felled: it can't be targeted or come back.</summary>
    private void Escape(Combatant creature)
    {
        creature.Escaped = true;
        creature.Defeated = true;
        UpdateDepths();
        Record(new EscapedFact(creature.DisplayName), subject: creature);
        if (!_sides[creature.Side].Members.Any(member => !member.Defeated))
        {
            _fledSide = creature.Side;
        }
    }

    private bool ShouldFlee(Combatant actor)
    {
        if (!_combat.Json.TryGetProperty("flee", out JsonElement rules))
        {
            return false;
        }

        string side = actor.Side == 0 ? "party" : "monsters";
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
    private Dictionary<Cell, int> CostsToReach(Combatant actor, Cell start, Cell goal, decimal within, HashSet<Cell> blocked)
    {
        List<GridCell> goals = [];
        for (int x = 0; x < _field!.Width; x++)
        {
            for (int y = 0; y < _field.Height; y++)
            {
                Cell cell = new(x, y);
                // A positive reach stops beside the target; within 0 means the
                // actor must enter the target's cell, which is valid for zones.
                if (_field.Distance(cell, goal) <= within && (within <= 0 || cell != goal) && _field.Passable(cell) && !blocked.Contains(cell) && _field.CanSee(cell, goal))
                {
                    goals.Add(cell);
                }
            }
        }

        HashSet<GridCell> blockedGrid = blocked.Select(cell => (GridCell)cell).ToHashSet();
        Dictionary<GridCell, int> costs = GridSearch.CostsToGoals(_field, goals, blockedGrid);
        if (costs.ContainsKey(start) || _field.Zones)
        {
            return costs.ToDictionary(entry => (Cell)entry.Key, entry => entry.Value);
        }

        // Sealed barrier fallback: prefer a reachable wall-opening encounter trigger,
        // otherwise advance to the reachable cell closest to the target.
        HashSet<GridCell> reachable = GridSearch.FloodFill(_field, start, blockedGrid);
        List<GridCell> triggerGoals = ReachableWallOpeningTriggers(actor, start, reachable);
        if (triggerGoals.Count > 0)
        {
            return GridSearch.CostsToGoals(_field, triggerGoals, blockedGrid)
                .ToDictionary(entry => (Cell)entry.Key, entry => entry.Value);
        }

        int startDistance = _field.Distance(start, goal);
        int bestDistance = startDistance;
        List<GridCell> closest = [];
        foreach (GridCell candidate in reachable)
        {
            if (candidate == (GridCell)start)
            {
                continue;
            }

            int distance = _field.Distance((Cell)candidate, goal);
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
            return GridSearch.CostsToGoals(_field, closest, blockedGrid)
                .ToDictionary(entry => (Cell)entry.Key, entry => entry.Value);
        }

        return costs.ToDictionary(entry => (Cell)entry.Key, entry => entry.Value);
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
                "monsters" => actor.Side != 0,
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

    /// <summary>The neighbouring cell on the cheapest way to the goal, the first in neighbour order on a tie, or null if none gets closer.</summary>
    private Cell? StepToward(Cell here, Dictionary<Cell, int> toGoal)
    {
        int now = toGoal.TryGetValue(here, out int cost) ? cost : int.MaxValue;
        return _field!.Neighbours(here)
            .Where(cell => toGoal.ContainsKey(cell))
            .Select(cell => (Cell: cell, Total: _field.Cost(cell) + toGoal[cell]))
            .Where(entry => entry.Total <= now && toGoal[entry.Cell] < now)
            .OrderBy(entry => entry.Total)
            .Select(entry => (Cell?)entry.Cell)
            .FirstOrDefault();
    }

    /// <summary>The open neighbouring cell that most increases the distance from the goal, or null if none does.</summary>
    private Cell? StepAway(Cell here, Cell goal, HashSet<Cell> blocked)
    {
        int now = _field!.Distance(here, goal);
        return _field.Neighbours(here)
            .Where(cell => !blocked.Contains(cell) && _field.Passable(cell))
            .Select(cell => (Cell: cell, Distance: _field.Distance(cell, goal)))
            .Where(entry => entry.Distance > now)
            .OrderByDescending(entry => entry.Distance)
            .Select(entry => (Cell?)entry.Cell)
            .FirstOrDefault();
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
        if (combatant.Escaped)
        {
            return false;
        }

        bool defeated = Evaluate(_combat, "$.defeated", new Scope(combatant.Creature, null)).Boolean;
        if (defeated == combatant.Defeated)
        {
            return false;
        }

        combatant.Defeated = defeated;
        UpdateDepths();
        Record(defeated ? new DefeatedFact(combatant.DisplayName) : new ReturnedFact(combatant.DisplayName), subject: combatant);
        return defeated;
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

    /// <summary>
    /// Reads a spell's price through the no-dice evaluator. A null result
    /// means at least one price depends on a value that cannot be previewed;
    /// the selected action must commit that price later through
    /// <see cref="SpellCostValuesAt"/>.
    /// </summary>
    private IReadOnlyDictionary<string, decimal>? PreviewSpellCostValues(Combatant caster, Definition spell)
    {
        RustyTales.Core.Domains.SpellPowerBounds bounds = RustyTales.Core.Domains.SpellPower.ResolveBounds(_rules, caster.Creature, spell, null);
        int power = _activeSpell == spell ? _activeSpellPower : bounds.Default;
        int maxPower = _activeSpell == spell ? _activeSpellMaxPower : bounds.Max;
        return PreviewSpellCostValuesAt(caster, spell, power, maxPower);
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
        List<(Combatant Owner, CombatItemCopy Copy)> consumedItems =
            RustyTales.Core.Domains.SpellItemCosts.SpendCombat(_rules, caster, _sides[caster.Side].Members, spell);
        foreach ((Combatant owner, CombatItemCopy copy) in consumedItems)
        {
            RefreshUsesForItemChange(owner, copy);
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
