using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Rules;

/// <summary>
/// The outcome of a check. <see cref="Total"/> is the roll plus its bonus and
/// modifiers; <see cref="Margin"/> is how far it beat the target (negative when
/// it failed); <see cref="Tier"/> is the first matching tier, or success/failure.
/// </summary>
public sealed record CheckResult(decimal Roll, decimal Bonus, decimal Modifier, decimal Total, decimal Target, decimal Margin, bool Success, string Tier);

/// <summary>
/// What an expression can read: the creatures, the parameters of the action
/// being used, the check being resolved, and for a class's modifier the
/// creature's level in that class. While a nested check resolves,
/// <see cref="Outer"/> is the check it was made during. Inside a condition's
/// own fields, <see cref="ConditionValues"/> are the values it was applied with.
/// A behavior controller supplies <see cref="BehaviorValues"/> for a selected
/// authored policy.
/// </summary>
/// <summary>
/// The fight an evaluator is resolving: the round, whether anyone is
/// surprised in it, how far apart two creatures are, and how far a creature
/// is from its nearest standing enemy. Without a field everyone is 1 apart.
/// </summary>
/// <param name="AlliesNear">How many of self's allies still fighting (not self) stand within 1 cell of target.</param>
public sealed record CombatMoment(
    int Round,
    bool SurpriseRound,
    Func<Creature, Creature, decimal> Distance,
    Func<Creature, decimal> Nearest,
    Func<Creature, Creature, bool> Sight,
    Func<Creature, Creature, decimal> AlliesNear,
    int Tick = 0,
    int Slot = 0,
    Func<Creature?, string, decimal>? EffectPower = null,
    Func<Creature?, string, decimal>? SideMetric = null,
    Func<Creature?, bool>? LeaderDown = null);

/// <summary>The hit location rolled for a combat strike and the defender's armor/defense there.</summary>
public sealed record HitLocationResult(string Id, string Name, decimal Defense);

public sealed record Scope(
    Creature? Self,
    Creature? Target,
    IReadOnlyDictionary<string, CompiledExpression>? Use = null,
    CheckResult? Check = null,
    IReadOnlyDictionary<string, Value>? Variables = null,
    int? ClassLevel = null,
    CheckResult? Outer = null,
    IReadOnlyDictionary<string, decimal>? ConditionValues = null,
    Definition? Class = null,
    Characters.ItemCopy? Item = null,
    IEnumerable<Characters.ItemCopy>? PartyItems = null,
    IReadOnlyDictionary<string, Value>? AreaVariables = null,
    IReadOnlyDictionary<string, Value>? BehaviorValues = null,
    int? PartySize = null,
    string? PartyFacing = null,
    long? CampaignSteps = null,
    long? CampaignTurns = null,
    decimal? CampaignDays = null,
    Domains.CalendarDate? CampaignDate = null,
    string? CampaignTransport = null,
    int? SelectedMember = null,
    string? SelectedMemberId = null,
    string? AreaId = null,
    IEnumerable<Creature>? PartyMembers = null,
    Kernel.Generation.GenScope? Gen = null,
    HitLocationResult? Hit = null,
    Characters.RankedSkill? Skill = null,
    Func<string, Campaigns.Edge?>? AreaEdge = null,
    decimal ActionCharge = 0m,
    long ActionHeldMs = 0,
    Func<string, string?, (string AreaId, int X, int Y)?>? LocateCharacter = null,
    Func<string, string>? OwnerOf = null,
    Func<int, bool, int>? CountWitnesses = null,
    Func<string, bool>? CharacterInSight = null,
    Func<string, string, Value?>? Memory = null,
    Func<string?, int>? FaultCount = null,
    string? SpeakerId = null,
    string? SpeakerFaction = null,
    string? SpeakerParty = null,
    Func<string?, int>? SpeakerAttitude = null,
    Func<string, string?, bool>? TopicAsked = null,
    Func<string, bool>? TopicKnown = null,
    Func<int, int, string?, (char Glyph, string Name)?>? TileAt = null,
    Func<string, int, (char Glyph, string Name)?>? TileAtDir = null,
    Func<int, int, string?, (string Id, string Kind)?>? ObjectAt = null,
    Func<string, string, string?, bool>? ObjectHasTag = null,
    Func<string, string, bool>? CharacterHasTag = null,
    Func<string, string, string?, string>? ObjectStateValue = null,
    Func<int>? AttachedCount = null,
    Func<string, bool>? IsAttached = null,
    Func<string, int, string?, int>? BoardGroupCount = null,
    Func<string, string?, int>? BoardLargestGroup = null,
    Func<string, string>? BehaviorState = null,
    Func<string, string, decimal>? BalanceAt = null,
    Func<string, string, Value?>? ScriptState = null,
    Func<string, string, string, decimal, string?, decimal>? KeyedMapGet = null,
    Func<string, string, string, string?, bool>? KeyedMapHas = null,
    Func<string, string, string?, int>? KeyedMapCount = null,
    Func<string, string, int, string?, bool>? KeyedBitTest = null,
    Func<string, string, string?, int>? KeyedBitCount = null,
    Func<string, string, string?, int>? KeyedBitFirst = null,
    int SpellPower = 1,
    int SpellMaxPower = 1,
    Definition? Spell = null,
    IReadOnlyDictionary<string, decimal>? UseValues = null);

/// <summary>
/// Evaluates checked expressions against creatures. Dice need a
/// <see cref="DiceRoller"/>; without one, rolling is an error.
/// </summary>
/// <exception cref="ExpressionException">Evaluation fails: a missing stat or table row, division by zero, and so on.</exception>
public sealed class Evaluator(RuleSet rules, DiceRoller? dice)
{
    private readonly HashSet<(Creature, string)> _computing = [];
    private readonly List<string> _trail = [];

    /// <summary>What it rolls with, or null.</summary>
    internal DiceRoller? Dice => dice;

    internal RuleSet Rules => rules;

    /// <summary>The fight this evaluator is resolving, read as combat.&lt;field&gt;; null outside one.</summary>
    public CombatMoment? Combat { get; set; }

    public Value Evaluate(CompiledExpression expression, Creature? self, Creature? target)
    {
        return Evaluate(expression, new Scope(self, target));
    }

    public Value Evaluate(CompiledExpression expression, Scope scope)
    {
        return new Run(this, expression, scope).Evaluate(expression.Root);
    }

    /// <summary>A stat's value for a creature, including modifiers; also built-ins and track reads.</summary>
    public Value Stat(Creature creature, string name)
    {
        if (RuleSet.BuiltInStats.ContainsKey(name))
        {
            return BuiltIn(creature, name);
        }

        // A track that has started is its own number: nothing to work out, so nothing to guard against.
        if (creature.Tracks.TryGetValue(name, out TrackValue? started) && started.Current is decimal current && rules.Tracks.ContainsKey(name))
        {
            return Value.Of(current);
        }

        if (!_computing.Add((creature, name)))
        {
            throw new ExpressionException(
                $"{creature.Label}.{name} depends on itself: {string.Join(" -> ", _trail)} -> {name}. Change one of these so the loop is broken.", 1);
        }

        _trail.Add(name);
        try
        {
            if (rules.TryTrack(name, out Definition? track, out bool maximum))
            {
                return Value.Of(maximum ? TrackMax(creature, track!) : TrackCurrent(creature, track!));
            }

            Value value = BaseStat(creature, name);
            if (value.Type != ExprType.Number)
            {
                return value;
            }

            decimal total = value.Number;
            foreach ((Definition source, Characters.ItemCopy? itemCopy) in creature.ModifierEntries())
            {
                foreach (Modifier modifier in rules.ModifiersOf(source))
                {
                    if (modifier.Stat == name)
                    {
                        _trail.Add($"modifier at {source.QualifiedId} {modifier.Path} ({source.File})");
                        total = Add(total, Evaluate(modifier.Value!, ModifierScope(creature, source, itemCopy)).Number, 1);
                        _trail.RemoveAt(_trail.Count - 1);
                    }
                }
            }

            if (creature.AdvancementBonuses.TryGetValue(name, out decimal advancementBonus))
            {
                total = Add(total, advancementBonus, 1);
            }

            foreach (KeyedModifier keyed in creature.KeyedModifiers)
            {
                if (keyed.Scope == KeyedModifier.StatScope && keyed.Target == name)
                {
                    total = Add(total, keyed.Value, 1);
                }
            }

            return Value.Of(total);
        }
        finally
        {
            _trail.RemoveAt(_trail.Count - 1);
            _computing.Remove((creature, name));
        }
    }

    /// <param name="extra">Added to the modifiers by whatever makes the check, such as an action's check_bonus (a range penalty, a charge).</param>
    public CheckResult Check(Definition check, Creature self, Creature? target, decimal extra = 0, decimal targetExtra = 0, HitLocationResult? hit = null)
    {
        decimal roll = Roll(check, self, target, hit);
        return CheckWithRoll(check, self, target, roll, extra, targetOverride: null, targetExtra, hit);
    }

    /// <summary>Makes the dice roll for a check without resolving its target or result.</summary>
    public decimal Roll(Definition check, Creature self, Creature? target, HitLocationResult? hit = null)
    {
        return Evaluate(rules.Expression(check, "$.roll"), new Scope(self, target, Hit: hit)).Number;
    }

    /// <summary>Resolves a check using a roll already made, such as a post-roll bonus.</summary>
    public CheckResult CheckWithRoll(Definition check, Creature self, Creature? target, decimal roll, decimal extra = 0, decimal? targetOverride = null, decimal targetExtra = 0, HitLocationResult? hit = null)
    {
        Scope checkScope = new(self, target, Hit: hit);
        decimal bonus = rules.TryExpression(check, "$.bonus", out CompiledExpression? bonusExpression)
            ? Evaluate(bonusExpression!, checkScope).Number
            : 0;
        decimal modifier = extra;
        foreach ((Definition source, Characters.ItemCopy? itemCopy) in self.ModifierEntries())
        {
            foreach (Modifier entry in rules.ModifiersOf(source))
            {
                // A modifier with "against" applies only when its target matches.
                if (entry.Check == check
                    && (entry.Against is null || (target is not null && Evaluate(entry.Against, ModifierScope(self, source, itemCopy) with { Target = target }).Boolean)))
                {
                    modifier = Add(modifier, Evaluate(entry.Value!, ModifierScope(self, source, itemCopy)).Number, 1);
                }
            }
        }

        foreach (KeyedModifier keyed in self.KeyedModifiers)
        {
            if (keyed.Scope == KeyedModifier.CheckScope && keyed.Target == check.QualifiedId)
            {
                modifier = Add(modifier, keyed.Value, 1);
            }
        }

        decimal needed = targetOverride ?? Add(Evaluate(rules.Expression(check, "$.target"), checkScope).Number, targetExtra, 1);
        return ResolveCheck(check, self, target, roll, bonus, modifier, needed, hit);
    }

    /// <summary>Classifies a check from components already resolved, such as a post-roll result.</summary>
    public CheckResult ResolveCheck(Definition check, Creature self, Creature? target, decimal roll, decimal bonus, decimal modifier, decimal needed, HitLocationResult? hit = null)
    {
        decimal total = Add(Add(roll, bonus, 1), modifier, 1);
        bool atLeast = check.Json.GetProperty("succeeds").GetString() == "at-least";
        bool success = atLeast ? total >= needed : total <= needed;
        decimal margin = Arithmetic(() => atLeast ? total - needed : needed - total, 1);
        CheckResult result = new(roll, bonus, modifier, total, needed, margin, success, success ? "success" : "failure");
        if (check.Json.TryGetProperty("tiers", out JsonElement tiers))
        {
            int index = 0;
            foreach (JsonElement tier in tiers.EnumerateArray())
            {
                CompiledExpression when = rules.Expression(check, $"$.tiers[{index}].when");
                if (Evaluate(when, new Scope(self, target, null, result, Hit: hit)).Boolean)
                {
                    return result with { Tier = tier.GetProperty("name").GetString()! };
                }

                index++;
            }
        }

        return result;
    }

    /// <summary>
    /// What a modifier from <paramref name="source"/> reads: the creature, its
    /// level in the source when that is a class, and the source's values when
    /// that is a condition.
    /// </summary>
    private static Scope ModifierScope(Creature creature, Definition source, Characters.ItemCopy? item = null)
    {
        bool isClass = source.Type == DefinitionTypes.Class;
        int? classLevel = isClass ? creature.ClassLevels[source] : null;
        IReadOnlyDictionary<string, decimal>? values = source.Type == DefinitionTypes.Condition ? ConditionValuesOf(creature, source) : null;
        return new Scope(creature, null, ClassLevel: classLevel, ConditionValues: values, Class: isClass ? source : null, Item: item);
    }

    /// <summary>A condition's values for a creature that has it: the values it was applied with, over the condition's defaults.</summary>
    public static IReadOnlyDictionary<string, decimal> ConditionValuesOf(Creature creature, Definition condition)
    {
        Dictionary<string, decimal> values = [];
        if (condition.Json.TryGetProperty("values", out JsonElement defaults))
        {
            foreach (JsonProperty value in defaults.EnumerateObject())
            {
                values[value.Name] = value.Value.GetDecimal();
            }
        }

        if (creature.InstantConditionValues.TryGetValue(condition, out Dictionary<string, decimal>? instantGiven))
        {
            foreach ((string name, decimal value) in instantGiven)
            {
                values[name] = value;
            }
        }
        else if (creature.ActiveConditions.TryGetValues(condition, out IReadOnlyDictionary<string, decimal> given))
        {
            foreach ((string name, decimal value) in given)
            {
                values[name] = value;
            }
        }

        return values;
    }

    private Value BaseStat(Creature creature, string name)
    {
        if (creature.Values.TryGetValue(name, out decimal given))
        {
            return Value.Of(given);
        }

        if (creature.Template is not null && rules.TryExpression(creature.Template, $"$.stats.{name}", out CompiledExpression? ownStat))
        {
            _trail.Add($"character stat at {creature.Template.QualifiedId} $.stats.{name} ({creature.Template.File})");
            try
            {
                return Evaluate(ownStat!, creature, null);
            }
            finally
            {
                _trail.RemoveAt(_trail.Count - 1);
            }
        }

        Stat stat = rules.Stats[name];
        if (stat.IsAttribute)
        {
            if (stat.Definition.Json.TryGetProperty("default", out JsonElement fallback))
            {
                return Value.Of(fallback.GetInt32());
            }

            throw new ExpressionException(
                $"{creature.Label} has no {name}, and attribute '{name}' has no default. Give {creature.Label} a \"{name}\" value.", 1);
        }

        return Evaluate(rules.Expression(stat.Definition, "$.value"), creature, null);
    }

    /// <summary>The track's current value; a creature that has none yet starts it (its start, else its maximum).</summary>
    public decimal TrackCurrent(Creature creature, Definition track)
    {
        StartTrack(creature, track);
        return creature.Track(track.Id).Current!.Value;
    }

    /// <summary>
    /// The creature's own maximum for the track (for the level track, plus
    /// each level's hp_bonus as the creature is now), or the track's maximum
    /// expression.
    /// </summary>
    public decimal TrackMax(Creature creature, Definition track)
    {
        if (creature.Tracks.TryGetValue(track.Id, out TrackValue? value) && value.Max is decimal own)
        {
            return Add(track == rules.LevelTrack ? Add(own, LevelBonus(creature), 1) : own, TrackModifiers(creature, track), 1);
        }

        if (rules.TryExpression(track, "$.max", out CompiledExpression? max))
        {
            return Add(Evaluate(max!, creature, null).Number, TrackModifiers(creature, track), 1);
        }

        string fix = creature.Template is not null
            ? $"Give character {creature.Template.QualifiedId} \"vitals\": {{ \"tracks\": {{ \"{track.Id}\": <expression> }} }}"
            : $"Give the track a \"max\", or give {creature.Label} \"max_{track.Id}\"";
        throw new ExpressionException($"{creature.Label} has no maximum {track.Id}, and track '{track.Id}' doesn't compute one. {fix}.", 1);
    }

    /// <summary>Total modifier/level bonus added on top of a stored base track maximum for <paramref name="track"/>.</summary>
    internal decimal TrackMaxBonus(Creature creature, Definition track) =>
        Add(track == rules.LevelTrack ? LevelBonus(creature) : 0m, TrackModifiers(creature, track), 1);

    /// <summary>What modifiers on the track add to its maximum, such as a toughness feat.</summary>
    private decimal TrackModifiers(Creature creature, Definition track)
    {
        decimal total = 0;
        foreach ((Definition source, Characters.ItemCopy? itemCopy) in creature.ModifierEntries())
        {
            foreach (Modifier modifier in rules.ModifiersOf(source).Where(modifier => modifier.Track == track))
            {
                total = Add(total, Evaluate(modifier.Value!, ModifierScope(creature, source, itemCopy)).Number, 1);
            }
        }

        return total;
    }

    /// <summary>One outgoing damage modifier that contributed to an attack's final damage.</summary>
    public sealed record OutgoingDamageContribution(
        Definition Source,
        Characters.ItemCopy? ItemCopy,
        decimal FlatDelta,
        decimal? Multiplier);

    /// <summary>Result of applying outgoing damage modifiers from an attacker against a defender.</summary>
    public sealed record OutgoingDamageAdjustment(
        decimal BaseAmount,
        decimal AdjustedAmount,
        IReadOnlyList<OutgoingDamageContribution> Contributions);

    /// <summary>
    /// Adjusts outgoing damage dealt by <paramref name="attacker"/> against <paramref name="defender"/>
    /// using matching <c>outgoing_damage</c> (and <c>"all"</c>) modifiers across the attacker's character,
    /// race, classes, features, conditions and equipment (plus <paramref name="activeItem"/> when used).
    /// Item modifiers with <c>when_used: true</c> apply only when <paramref name="activeItem"/> is that
    /// exact item copy. Additive <c>value</c> deltas apply first (clamped at 0), followed by multiplicative
    /// <c>multiplier</c> factors (clamped at 0 and floored when any multiplier applies).
    /// </summary>
    public OutgoingDamageAdjustment AdjustOutgoingDamage(
        Creature attacker,
        Creature defender,
        string? damageType,
        decimal amount,
        Characters.ItemCopy? activeItem = null)
    {
        decimal clampedBase = Math.Max(0m, amount);
        if (clampedBase <= 0m)
        {
            return new OutgoingDamageAdjustment(clampedBase, clampedBase, []);
        }

        decimal flat = 0m;
        decimal factor = 1m;
        bool hasMultiplier = false;
        List<OutgoingDamageContribution> contributions = [];
        bool sawActiveItem = false;

        IEnumerable<(Definition Source, Characters.ItemCopy? Item)> entries = attacker.ModifierEntries();
        foreach ((Definition source, Characters.ItemCopy? itemCopy) in entries)
        {
            if (activeItem is not null && itemCopy is not null && ReferenceEquals(activeItem.Identity, itemCopy.Identity))
            {
                sawActiveItem = true;
            }

            ApplyOutgoingModifiersFrom(source, itemCopy);
        }

        if (activeItem is not null && !sawActiveItem)
        {
            ApplyOutgoingModifiersFrom(activeItem.Item, activeItem);
        }

        if (contributions.Count == 0)
        {
            return new OutgoingDamageAdjustment(clampedBase, clampedBase, contributions);
        }

        decimal adjusted = Math.Max(0m, Add(clampedBase, flat, 1));
        if (hasMultiplier)
        {
            adjusted = decimal.Floor(Arithmetic(() => adjusted * factor, 1));
        }

        return new OutgoingDamageAdjustment(clampedBase, Math.Max(0m, adjusted), contributions);

        void ApplyOutgoingModifiersFrom(Definition source, Characters.ItemCopy? itemCopy)
        {
            foreach (Modifier modifier in rules.ModifiersOf(source))
            {
                if (modifier.OutgoingDamageType is not string targetType
                    || (targetType != "all" && (damageType is null || targetType != damageType)))
                {
                    continue;
                }

                if (modifier.WhenUsed
                    && (activeItem is null || itemCopy is null || !ReferenceEquals(activeItem.Identity, itemCopy.Identity)))
                {
                    continue;
                }

                Scope scope = ModifierScope(attacker, source, itemCopy) with { Target = defender };
                if (modifier.Against is not null && !Evaluate(modifier.Against, scope).Boolean)
                {
                    continue;
                }

                decimal flatDelta = 0m;
                if (modifier.Value is not null)
                {
                    flatDelta = Evaluate(modifier.Value, scope).Number;
                    flat = Add(flat, flatDelta, 1);
                }

                decimal? multApplied = null;
                if (modifier.Multiplier is not null)
                {
                    decimal multiplier = Math.Max(0m, Evaluate(modifier.Multiplier, scope).Number);
                    factor = Arithmetic(() => factor * multiplier, 1);
                    hasMultiplier = true;
                    multApplied = multiplier;
                }

                contributions.Add(new OutgoingDamageContribution(source, itemCopy, flatDelta, multApplied));
            }
        }
    }

    /// <summary>
    /// Adjusts incoming typed damage for <paramref name="defender"/> using matching
    /// <c>damage_type</c> (and <c>"all"</c>) modifiers across its character, race,
    /// classes, features, conditions and equipment. Additive <c>value</c> deltas
    /// apply first (clamped at 0), followed by multiplicative <c>multiplier</c>
    /// factors (clamped at 0 and rounded down when any multiplier applies).
    /// </summary>
    public decimal AdjustDamage(Creature defender, Creature? attacker, string? damageType, decimal amount)
    {
        if (damageType is null || amount <= 0)
        {
            return Math.Max(0, amount);
        }

        (decimal adjusted, bool hasMultiplier) = ComputeDamageTypeAdjustment(defender, attacker, defender.ModifierEntries(), damageType, amount);
        if (hasMultiplier)
        {
            adjusted = decimal.Floor(adjusted);
        }

        return Math.Max(0, adjusted);
    }

    /// <summary>
    /// Adjusts an incoming <paramref name="stimulusType"/> amount across <paramref name="sources"/>
    /// (holder definition, bound materials, active conditions, and for creatures their full
    /// <see cref="Creature.ModifierEntries"/>) using the exact same add-then-multiply
    /// <c>damage_type</c> arithmetic as <see cref="AdjustDamage"/>, WITHOUT integer flooring so
    /// fractional exposure (for example <c>1 * 0.5 = 0.5</c> on a soaked holder) is preserved.
    /// </summary>
    public decimal AdjustStimulus(
        string? stimulusType,
        decimal amount,
        IEnumerable<Definition> sources,
        Creature? creature = null,
        Creature? attacker = null,
        Func<Definition, IReadOnlyDictionary<string, decimal>?>? conditionValuesLookup = null) =>
        AdjustStimulus(
            stimulusType,
            amount,
            sources.Select(s => (s, (Characters.ItemCopy?)null)),
            creature,
            attacker,
            conditionValuesLookup);

    /// <summary>
    /// Adjusts an incoming <paramref name="stimulusType"/> amount across <paramref name="sources"/>
    /// paired with their live <see cref="Characters.ItemCopy"/> (when coming from equipped gear or
    /// an item recipient) so <c>item.state.*</c> modifiers evaluate on stimuli as well as direct damage.
    /// </summary>
    public decimal AdjustStimulus(
        string? stimulusType,
        decimal amount,
        IEnumerable<(Definition Source, Characters.ItemCopy? Item)> sources,
        Creature? creature = null,
        Creature? attacker = null,
        Func<Definition, IReadOnlyDictionary<string, decimal>?>? conditionValuesLookup = null)
    {
        if (stimulusType is null || amount <= 0)
        {
            return Math.Max(0, amount);
        }

        (decimal adjusted, _) = ComputeDamageTypeAdjustment(creature, attacker, sources, stimulusType, amount, conditionValuesLookup);
        return Math.Max(0, adjusted);
    }

    private (decimal Adjusted, bool HasMultiplier) ComputeDamageTypeAdjustment(
        Creature? defender,
        Creature? attacker,
        IEnumerable<(Definition Source, Characters.ItemCopy? Item)> sources,
        string damageType,
        decimal amount,
        Func<Definition, IReadOnlyDictionary<string, decimal>?>? conditionValuesLookup = null)
    {
        decimal flat = 0;
        decimal factor = 1;
        bool hasMultiplier = false;
        foreach ((Definition source, Characters.ItemCopy? itemCopy) in sources)
        {
            foreach (Modifier modifier in rules.ModifiersOf(source))
            {
                if (modifier.DamageType is not string targetType
                    || (targetType != damageType && targetType != "all"))
                {
                    continue;
                }

                Scope scope = defender is not null
                    ? ModifierScope(defender, source, itemCopy)
                    : new Scope(null, null, Item: itemCopy, ConditionValues: conditionValuesLookup?.Invoke(source));
                if (modifier.Against is not null
                    && (attacker is null || !Evaluate(modifier.Against, scope with { Target = attacker }).Boolean))
                {
                    continue;
                }

                if (modifier.Value is not null)
                {
                    flat = Add(flat, Evaluate(modifier.Value, scope).Number, 1);
                }

                if (modifier.Multiplier is not null)
                {
                    decimal multiplier = Math.Max(0, Evaluate(modifier.Multiplier, scope).Number);
                    factor = Arithmetic(() => factor * multiplier, 1);
                    hasMultiplier = true;
                }
            }
        }

        decimal adjusted = Math.Max(0, Add(amount, flat, 1));
        if (hasMultiplier)
        {
            adjusted = Arithmetic(() => adjusted * factor, 1);
        }

        return (Math.Max(0, adjusted), hasMultiplier);
    }

    /// <summary>
    /// Computes <paramref name="defender"/>'s armor/defense value for hit location <paramref name="locationId"/>
    /// in <paramref name="combat"/>: the defender's own <c>location_defense</c> or location <c>defense</c>
    /// expression or <c>hit_locations.default_defense</c> (else 0), plus matching <c>location</c> (and <c>"all"</c>)
    /// modifiers from equipment, conditions, race, classes, features, and its own definition.
    /// </summary>
    public decimal LocationDefense(Creature defender, Definition combat, string locationId)
    {
        decimal total = 0m;
        if (defender.Template is not null
            && rules.TryExpression(defender.Template, $"$.combat.location_defense.{locationId}", out CompiledExpression? ownDefense))
        {
            total = Evaluate(ownDefense!, defender, null).Number;
        }
        else if (combat.Json.TryGetProperty("hit_locations", out JsonElement hl))
        {
            bool found = false;
            JsonElement locs = hl.GetProperty("locations");
            for (int i = 0; i < locs.GetArrayLength(); i++)
            {
                if (string.Equals(locs[i].GetProperty("id").GetString(), locationId, StringComparison.Ordinal))
                {
                    if (rules.TryExpression(combat, $"$.hit_locations.locations[{i}].defense", out CompiledExpression? locDef))
                    {
                        total = Evaluate(locDef!, defender, null).Number;
                        found = true;
                    }

                    break;
                }
            }

            if (!found && rules.TryExpression(combat, "$.hit_locations.default_defense", out CompiledExpression? defaultDef))
            {
                total = Evaluate(defaultDef!, defender, null).Number;
            }
        }

        foreach ((Definition source, Characters.ItemCopy? itemCopy) in defender.ModifierEntries())
        {
            foreach (Modifier modifier in rules.ModifiersOf(source))
            {
                if (modifier.Location is string targetLoc
                    && (string.Equals(targetLoc, locationId, StringComparison.Ordinal) || targetLoc == "all")
                    && modifier.Value is not null)
                {
                    total = Add(total, Evaluate(modifier.Value, ModifierScope(defender, source, itemCopy)).Number, 1);
                }
            }
        }

        return total;
    }

    /// <summary>Returns every declared hit location's defense for <paramref name="defender"/>, or null when <paramref name="combat"/> defines no hit locations.</summary>
    public IReadOnlyDictionary<string, decimal>? AllLocationDefenses(Creature defender, Definition combat)
    {
        if (!combat.Json.TryGetProperty("hit_locations", out JsonElement hl))
        {
            return null;
        }

        Dictionary<string, decimal> result = new(StringComparer.Ordinal);
        foreach (JsonElement loc in hl.GetProperty("locations").EnumerateArray())
        {
            string id = loc.GetProperty("id").GetString()!;
            result[id] = LocationDefense(defender, combat, id);
        }

        return result;
    }

    /// <summary>The track's maximum for the creature, or null when neither the creature nor the track gives one.</summary>
    public decimal? KnownTrackMax(Creature creature, Definition track)
    {
        bool known = (creature.Tracks.TryGetValue(track.Id, out TrackValue? value) && value.Max is not null) || rules.TryExpression(track, "$.max", out _);
        return known ? TrackMax(creature, track) : null;
    }

    /// <summary>What the hp_bonus of every level the creature has adds to the level track, as it is now.</summary>
    public decimal LevelBonus(Creature creature)
    {
        decimal total = 0;
        foreach ((Definition characterClass, int classLevel) in creature.LevelsTaken)
        {
            int tableLen = characterClass.Json.GetProperty("levels").GetArrayLength();
            CompiledExpression? bonus = null;
            if (classLevel <= tableLen)
            {
                rules.TryExpression(characterClass, $"$.levels[{classLevel - 1}].hp_bonus", out bonus);
            }
            else if (!rules.TryExpression(characterClass, "$.hp_bonus_formula", out bonus) && tableLen > 0)
            {
                rules.TryExpression(characterClass, $"$.levels[{tableLen - 1}].hp_bonus", out bonus);
            }

            if (bonus is not null)
            {
                total = Add(total, Evaluate(bonus, new Scope(creature, null, ClassLevel: classLevel, Class: characterClass)).Number, 1);
            }
        }

        return total;
    }

    /// <summary>The track's minimum for the creature, or null when it has no floor.</summary>
    public decimal? TrackMin(Creature creature, Definition track)
    {
        return rules.TryExpression(track, "$.min", out CompiledExpression? min) ? Evaluate(min!, creature, null).Number : null;
    }

    /// <summary>How high healing can take the track: its restore cap, else its maximum.</summary>
    public decimal TrackRestoreCap(Creature creature, Definition track)
    {
        return rules.TryExpression(track, "$.restore_cap", out CompiledExpression? cap) ? Evaluate(cap!, creature, null).Number : TrackMax(creature, track);
    }

    /// <summary>Sets the track's current value to its start (else its maximum) if the creature has none.</summary>
    public void StartTrack(Creature creature, Definition track)
    {
        TrackValue value = creature.Track(track.Id);
        value.Current ??= rules.TryExpression(track, "$.start", out CompiledExpression? start)
            ? Evaluate(start!, creature, null).Number
            : TrackMax(creature, track);
    }

    private static decimal Add(decimal left, decimal right, int column) => Arithmetic(() => left + right, column);

    private static decimal Arithmetic(Func<decimal> operation, int column)
    {
        try
        {
            return operation();
        }
        catch (OverflowException)
        {
            throw new ExpressionException("A result is too large to be a number.", column);
        }
    }

    /// <summary>Total weight of carried currency on <paramref name="creature"/> using each currency definition's optional <c>weight</c> per unit.</summary>
    public decimal CurrencyWeightOf(Creature creature)
    {
        decimal total = 0m;
        foreach ((string currencyId, decimal amount) in creature.Balances)
        {
            if (amount <= 0m)
            {
                continue;
            }

            if (rules.Currencies.TryGetValue(currencyId, out Definition? currency)
                && currency.Json.TryGetProperty("weight", out JsonElement weightEl)
                && weightEl.ValueKind == JsonValueKind.Number)
            {
                decimal unitWeight = weightEl.GetDecimal();
                if (unitWeight > 0m)
                {
                    total = Add(total, Arithmetic(() => amount * unitWeight, 1), 1);
                }
            }
        }

        return total;
    }

    private Value BuiltIn(Creature creature, string name)
    {
        switch (name)
        {
            case "id":
                return Value.Of(creature.CharacterId ?? "");
            case "level":
                return creature.Level is int level
                    ? Value.Of(level)
                    : throw new ExpressionException($"{creature.Label} has no level. Give {creature.Label} a \"level\".", 1);
            case "classes":
                return Value.Of(creature.AdvancingClasses ?? creature.ClassLevels.Count);
            case "former_level":
                return Value.Of(creature.FormerLevel);
            case "row":
                return Value.Of(creature.Row);
            case "depth":
                return Value.Of(creature.Depth);
            case "group":
                return Value.Of(creature.Group);
            case "age":
                return Value.Of(creature.Age);
            case "dead":
                return Value.Of(creature.Durable.Dead);
            case "equipped_weight":
                return Value.Of(creature.EquippedWeight);
            case "pack_weight":
                return Value.Of(creature.PackWeight);
            case "currency_weight":
                return Value.Of(CurrencyWeightOf(creature));
            case "carried_weight":
                return Value.Of(Add(creature.CarriedWeight, CurrencyWeightOf(creature), 1));
            case "class":
                // A character may have no class, which reads as ""; a creature written out for a test has left it out.
                return creature.Class is not null || creature.CharacterId is not null
                    ? Value.Of(creature.Class?.Id ?? "")
                    : throw new ExpressionException($"{creature.Label} has no class. Give {creature.Label} a \"class\" (or a \"character\" that has one).", 1);

            default:
                return creature.Race is not null || creature.CharacterId is not null
                    ? Value.Of(creature.Race?.Id ?? "")
                    : throw new ExpressionException($"{creature.Label} has no race. Give {creature.Label} a \"race\".", 1);
        }
    }

    private sealed class Run(Evaluator evaluator, CompiledExpression expression, Scope scope)
    {
        public Value Evaluate(Expr expr)
        {
            switch (expr)
            {
                case NumberLiteral number:
                    return Value.Of(number.Value);
                case BooleanLiteral boolean:
                    return Value.Of(boolean.Value);
                case TextLiteral text:
                    return Value.Of(text.Value);
                case DiceLiteral diceLiteral:
                    return Value.Of(Roll(diceLiteral.Count, diceLiteral.Sides, diceLiteral.Column));
                case PathExpr path:
                    return ReadPath(path);
                case UnaryExpr unary:
                    Value operand = Evaluate(unary.Operand);
                    return unary.Operator == "not" ? Value.Of(!operand.Boolean) : Value.Of(-operand.Number);
                case BinaryExpr binary:
                    return EvaluateBinary(binary);
                case ConditionalExpr conditional:
                    return Evaluate(conditional.Condition).Boolean ? Evaluate(conditional.Then) : Evaluate(conditional.Else);
                case CallExpr call:
                    return EvaluateCall(call);
                default:
                    throw new InvalidOperationException($"Unhandled expression {expr}.");
            }
        }

        private Value ReadPath(PathExpr path)
        {
            if (path.Root is "gen" or "cell")
            {
                return scope.Gen?.Read(path)
                    ?? throw new ExpressionException($"{path.Root}.{path.Name} has no value here: it is read while a generator runs.", path.Column);
            }

            if (path.Root == "use")
            {
                if (scope.UseValues is not null && scope.UseValues.TryGetValue(path.Name, out decimal snapshotted))
                {
                    return Value.Of(snapshotted);
                }

                if (scope.Use is null || !scope.Use.TryGetValue(path.Name, out CompiledExpression? parameter))
                {
                    throw new ExpressionException($"use.{path.Name} has no value: the action wasn't used with that parameter.", path.Column);
                }

                // Parameters are evaluated where they're read, against the same creatures.
                return evaluator.Evaluate(parameter, scope with { Use = null, UseValues = null, Check = null });
            }

            if (path.Root == "campaign")
            {
                if (path.Key is null)
                {
                    return path.Name switch
                    {
                        "steps" => scope.CampaignSteps is long steps
                            ? Value.Of(steps)
                            : throw new ExpressionException("campaign.steps has no value here: there is no campaign running.", path.Column),
                        "turns" => scope.CampaignTurns is long turns
                            ? Value.Of(turns)
                            : throw new ExpressionException("campaign.turns has no value here: there is no campaign running.", path.Column),
                        "days" => scope.CampaignDays is decimal days
                            ? Value.Of(days)
                            : throw new ExpressionException("campaign.days has no value here: there is no campaign running.", path.Column),
                        "hour" => scope.CampaignDate is Domains.CalendarDate date
                            ? Value.Of(date.HourOfDay)
                            : throw new ExpressionException("campaign.hour has no value here: there is no campaign running.", path.Column),
                        "minute" => scope.CampaignDate is Domains.CalendarDate date
                            ? Value.Of(date.Minute)
                            : throw new ExpressionException("campaign.minute has no value here: there is no campaign running.", path.Column),
                        "day" => scope.CampaignDate is Domains.CalendarDate date
                            ? Value.Of(date.Day)
                            : throw new ExpressionException("campaign.day has no value here: there is no campaign running.", path.Column),
                        "month" => scope.CampaignDate is Domains.CalendarDate date
                            ? Value.Of(date.Month)
                            : throw new ExpressionException("campaign.month has no value here: there is no campaign running.", path.Column),
                        "year" => scope.CampaignDate is Domains.CalendarDate date
                            ? Value.Of(date.Year)
                            : throw new ExpressionException("campaign.year has no value here: there is no campaign running.", path.Column),
                        "is_day" => scope.CampaignDate is Domains.CalendarDate date
                            ? Value.Of(date.IsDaylight)
                            : throw new ExpressionException("campaign.is_day has no value here: there is no campaign running.", path.Column),
                        "date" => scope.CampaignDate is Domains.CalendarDate date
                            ? Value.Of(date.Formatted)
                            : throw new ExpressionException("campaign.date has no value here: there is no campaign running.", path.Column),
                        "transport" => scope.CampaignTransport is string transport
                            ? Value.Of(transport)
                            : throw new ExpressionException("campaign.transport has no value here: there is no campaign running.", path.Column),
                        "selected_member" => scope.SelectedMember is int selSlot
                            ? Value.Of(selSlot)
                            : throw new ExpressionException("campaign.selected_member has no value here: there is no campaign running.", path.Column),
                        "selected_member_id" => scope.SelectedMemberId is string selId
                            ? Value.Of(selId)
                            : throw new ExpressionException("campaign.selected_member_id has no value here: there is no campaign running.", path.Column),
                        _ => throw new ExpressionException($"campaign.{path.Name} has no value here.", path.Column),
                    };
                }

                return scope.Variables is not null && scope.Variables.TryGetValue(path.Key, out Value variable)
                    ? variable
                    : throw new ExpressionException($"campaign.var.{path.Key} has no value here: there is no campaign running.", path.Column);
            }

            if (path.Root == "area")
            {
                if (path.Key is null && path.Name == "id")
                {
                    return scope.AreaId is string areaId
                        ? Value.Of(areaId)
                        : throw new ExpressionException("area.id has no value here: there is no current area.", path.Column);
                }

                if (path.Key is string edgeKey && path.Name is "edge" or "edge_open")
                {
                    Campaigns.Edge? edge = scope.AreaEdge?.Invoke(edgeKey);
                    return path.Name == "edge_open"
                        ? Value.Of(edge == Campaigns.Edge.Open)
                        : Value.Of(edge is Campaigns.Edge found ? Campaigns.EdgeNames.Name(found) : "");
                }

                string varName = path.Key ?? path.Name;
                return scope.AreaVariables is not null && scope.AreaVariables.TryGetValue(varName, out Value variable)
                    ? variable
                    : throw new ExpressionException($"area.var.{varName} has no value here: there is no current area.", path.Column);
            }

            if (path.Root == "behavior")
            {
                return scope.BehaviorValues is not null && scope.BehaviorValues.TryGetValue(path.Name, out Value parameter)
                    ? parameter
                    : throw new ExpressionException($"behavior.{path.Name} has no value here: no authored behavior parameter was supplied.", path.Column);
            }

            if (path.Root == "skill")
            {
                Characters.RankedSkill skill = scope.Skill ?? throw new ExpressionException($"skill.{path.Name} has no value here: no ranked skill is being raised.", path.Column);
                return path.Name switch
                {
                    "level" => Value.Of(skill.Level),
                    "tier" => Value.Of(skill.Tier),
                    "next_level" => Value.Of(skill.Level + 1),
                    _ => throw new ExpressionException($"skill.{path.Name} has no value here.", path.Column),
                };
            }

            if (path.Root == "action")
            {
                return path.Name switch
                {
                    "charge" => Value.Of(scope.ActionCharge),
                    "held_ms" => Value.Of(scope.ActionHeldMs),
                    _ => throw new ExpressionException($"action.{path.Name} has no value here.", path.Column),
                };
            }

            if (path.Root == "spell")
            {
                return path.Name switch
                {
                    "power" => Value.Of(scope.SpellPower),
                    "max_power" => Value.Of(scope.SpellMaxPower),
                    "level" => Value.Of(ResolveSpellLevel(scope.Spell, scope.Self)),
                    "id" => Value.Of(scope.Spell?.Id ?? ""),
                    "school" => Value.Of(scope.Spell is Definition sp && sp.Json.TryGetProperty("school", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString()! : ""),
                    _ => throw new ExpressionException($"spell.{path.Name} has no value here.", path.Column),
                };
            }

            if (path.Root == "class")
            {
                if (scope.Class is not Definition current)
                {
                    throw new ExpressionException($"class.{path.Name} has no value here: it is read in a class's own fields, reclass guards and inside class_min() and the like.", path.Column);
                }

                if (path.Name == "id")
                {
                    return Value.Of(current.Id);
                }

                if (scope.ClassLevel is not int classLevel)
                {
                    throw new ExpressionException($"class.{path.Name} has no value here: it is read in a class's own fields and inside class_min() and the like.", path.Column);
                }

                return Value.Of(classLevel);
            }

            if (path.Root == "hit")
            {
                return path.Name switch
                {
                    "location" => Value.Of(scope.Hit?.Id ?? string.Empty),
                    "defense" => Value.Of(scope.Hit?.Defense ?? 0m),
                    _ => throw new ExpressionException($"hit.{path.Name} has no value here.", path.Column),
                };
            }

            if (path.Root == "combat")
            {
                CombatMoment fight = evaluator.Combat ?? throw new ExpressionException($"combat.{path.Name} has no value outside a fight.", path.Column);
                if (path.Key is string effectTag && path.Name == "effect")
                {
                    return Value.Of(fight.EffectPower?.Invoke(scope.Target ?? scope.Self, effectTag) ?? 0m);
                }

                switch (path.Name)
                {
                    case "round":
                        return Value.Of(fight.Round);
                    case "tick":
                        return Value.Of(fight.Tick);
                    case "slot":
                        return Value.Of(fight.Slot);
                    case "surprise_round":
                        return Value.Of(fight.SurpriseRound);
                    case "nearest":
                        return Value.Of(fight.Nearest(scope.Self ?? throw new ExpressionException("combat.nearest needs a self creature.", path.Column)));
                    case "allies_near":
                        Creature flanker = scope.Self ?? throw new ExpressionException("combat.allies_near needs a self creature.", path.Column);
                        Creature flanked = scope.Target ?? throw new ExpressionException("combat.allies_near needs a target creature; it is read where an action looks at its target.", path.Column);
                        return Value.Of(fight.AlliesNear(flanker, flanked));
                    case "sight":
                        Creature looking = scope.Self ?? throw new ExpressionException("combat.sight needs a self creature.", path.Column);
                        Creature seen = scope.Target ?? throw new ExpressionException("combat.sight needs a target creature; it is read where an action looks at its target.", path.Column);
                        return Value.Of(fight.Sight(looking, seen));
                    case "side_count" or "side_initial" or "side_defeated" or "side_casualty_fraction"
                        or "side_hp" or "side_max_hp" or "side_hp_fraction"
                        or "foe_count" or "foe_initial" or "foe_defeated"
                        or "foe_hp" or "foe_max_hp" or "foe_hp_fraction":
                        return Value.Of(fight.SideMetric?.Invoke(scope.Self, path.Name) ?? 0m);
                    case "leader_down":
                        return Value.Of(fight.LeaderDown?.Invoke(scope.Self) ?? false);
                    default:
                        Creature from = scope.Self ?? throw new ExpressionException("combat.distance needs a self creature.", path.Column);
                        Creature to = scope.Target ?? throw new ExpressionException("combat.distance needs a target creature; it is read where an action looks at its target.", path.Column);
                        return Value.Of(fight.Distance(from, to));
                }
            }

            if (path.Root == "item")
            {
                Characters.ItemCopy copy = scope.Item ?? throw new ExpressionException($"item.{path.Name} has no value here: it is read in a class's equipment rule, inside equipped() and carried(), and in an item's own operations.", path.Column);
                Definition item = copy.Item;
                if (path.Key is string itemTag && path.Name == "tag")
                {
                    return Value.Of(evaluator.Rules.HasTag(item, itemTag));
                }

                if (path.Key is string stateKey && path.Name == "state")
                {
                    if (copy.State.TryGetValue(stateKey, out Value held))
                    {
                        return held;
                    }

                    // An item that doesn't carry the key reads the declared value (built-ins: identified, not cursed, no charges).
                    return evaluator.Rules.ItemStates.TryGetValue(stateKey, out Definition? declared)
                        ? evaluator.Evaluate(evaluator.Rules.Expression(declared, "$.initial"), null, null)
                        : stateKey switch
                        {
                            Characters.ItemStates.Identified => Value.Of(true),
                            Characters.ItemStates.Cursed => Value.Of(false),
                            _ => Value.Of(0m),
                        };
                }

                if (path.Key is string propKey && path.Name is "prop" or "prop_text" or "prop_flag")
                {
                    return path.Name switch
                    {
                        "prop" => copy.Props.TryGetValue(propKey, out Value pv) && pv.Type == ExprType.Number ? pv : Value.Of(0m),
                        "prop_text" => copy.Props.TryGetValue(propKey, out Value pv) && pv.Type == ExprType.Text ? pv : Value.Of(""),
                        _ => copy.Props.TryGetValue(propKey, out Value pv) && pv.Type == ExprType.Boolean ? pv : Value.Of(false),
                    };
                }

                return path.Name switch
                {
                    "id" => Value.Of(item.Id),
                    "name" => Value.Of(copy.EffectiveName),
                    "unknown_name" => Value.Of(copy.EffectiveUnknownName ?? ""),
                    "display_name" => Value.Of(copy.DisplayName),
                    "kind" => Value.Of(item.Json.GetProperty("kind").GetString()!),
                    "owner" => Value.Of(copy.Owner ?? "none"),
                    "weight" => Value.Of(copy.UnitWeight),
                    "count" => Value.Of(copy.Count),
                    "level" => Value.Of(copy.Level ?? 0),
                    _ => Value.Of(copy.UnitCost),
                };
            }

            if (path.Root == "condition")
            {
                return scope.ConditionValues is not null && scope.ConditionValues.TryGetValue(path.Name, out decimal conditionValue)
                    ? Value.Of(conditionValue)
                    : throw new ExpressionException($"condition.{path.Name} has no value here: it is read inside a condition's own fields.", path.Column);
            }

            if (path.Root is "check" or "outer")
            {
                CheckResult check = (path.Root == "check" ? scope.Check : scope.Outer)
                    ?? throw new ExpressionException(path.Root == "check"
                        ? $"check.{path.Name} has no value outside a check."
                        : $"outer.{path.Name} has no value here: it reads the check a nested check was made during, and there is none.", path.Column);
                return Value.Of(path.Name switch
                {
                    "roll" => check.Roll,
                    "total" => check.Total,
                    "target" => check.Target,
                    _ => check.Margin,
                });
            }

            Creature? creature = path.Root == "self" ? scope.Self : scope.Target;
            if (creature is null)
            {
                throw new ExpressionException($"'{path.Root}.{path.Name}' needs a {path.Root} creature, but none was given.", path.Column);
            }

            if (path.Key is string key)
            {
                return path.Name switch
                {
                    "rolled" => Value.Of(creature.Rolled.GetValueOrDefault(key)),
                    "tag" => Value.Of(creature.HasTag(evaluator.Rules, key)),
                    "trait" => Value.Of(creature.Traits.TryGetValue(key, out string? tv) ? tv : ""),
                    "combat_effect" => Value.Of(evaluator.Combat?.EffectPower?.Invoke(creature, key) ?? 0m),
                    _ => Value.Of(creature.Conditions.Any(held => held.Id == key)),
                };
            }

            try
            {
                return evaluator.Stat(creature, path.Name);
            }
            catch (ExpressionException exception) when (exception.Column == 1 && path.Column != 1)
            {
                throw new ExpressionException(exception.Message, path.Column);
            }
        }

        private Value EvaluateBinary(BinaryExpr binary)
        {
            if (binary.Operator == "and")
            {
                return Value.Of(Evaluate(binary.Left).Boolean && Evaluate(binary.Right).Boolean);
            }

            if (binary.Operator == "or")
            {
                return Value.Of(Evaluate(binary.Left).Boolean || Evaluate(binary.Right).Boolean);
            }

            Value left = Evaluate(binary.Left);
            Value right = Evaluate(binary.Right);
            switch (binary.Operator)
            {
                case "+":
                    if (left.Type == ExprType.Text && right.Type == ExprType.Text)
                    {
                        return Value.Of(left.Text + right.Text);
                    }

                    return Value.Of(Add(left.Number, right.Number, binary.Column));
                case "-":
                    return Value.Of(Arithmetic(() => left.Number - right.Number, binary.Column));
                case "*":
                    return Value.Of(Arithmetic(() => left.Number * right.Number, binary.Column));
                case "/":
                    if (right.Number == 0)
                    {
                        throw new ExpressionException("Division by zero.", binary.Column);
                    }

                    return Value.Of(Arithmetic(() => left.Number / right.Number, binary.Column));
                case "%":
                    if (right.Number == 0)
                    {
                        throw new ExpressionException("Remainder of division by zero.", binary.Column);
                    }

                    return Value.Of(left.Number % right.Number);
                case "<":
                    return Value.Of(left.Number < right.Number);
                case "<=":
                    return Value.Of(left.Number <= right.Number);
                case ">":
                    return Value.Of(left.Number > right.Number);
                case ">=":
                    return Value.Of(left.Number >= right.Number);
                case "==":
                    return Value.Of(left == right);
                default:
                    return Value.Of(left != right);
            }
        }

        private Value EvaluateCall(CallExpr call)
        {
            if (call.Function == "table")
            {
                CompiledTable table = expression.Tables[call];
                List<Value> keys = call.Arguments.Skip(1).Select(Evaluate).ToList();
                return table.Lookup(keys)
                    ?? throw new ExpressionException(
                        $"Table '{table.Definition.Id}' has no row for ({string.Join(", ", keys)}).", call.Column);
            }

            if (call.Function is "class_min" or "class_max" or "class_sum")
            {
                Creature self = scope.Self ?? throw new ExpressionException($"{call.Function}() needs a self creature, but none was given.", call.Column);

                // A creature given only a class and a level has that one class.
                IReadOnlyDictionary<Definition, int> classes = self.ClassLevels.Count > 0 || self.Class is null || self.Level is not int level
                    ? self.ClassLevels
                    : new Dictionary<Definition, int> { [self.Class] = level };
                if (classes.Count == 0)
                {
                    throw new ExpressionException($"{self.Label} has no class for {call.Function}() to go over. Give {self.Label} a \"class\" and \"level\".", call.Column);
                }

                List<decimal> each = classes
                    .Select(entry => new Run(evaluator, expression, scope with { Class = entry.Key, ClassLevel = entry.Value }).Evaluate(call.Arguments[0]).Number)
                    .ToList();
                return Value.Of(call.Function switch
                {
                    "class_min" => each.Min(),
                    "class_max" => each.Max(),
                    _ => each.Aggregate(0m, (total, value) => Add(total, value, call.Column)),
                });
            }

            if (call.Function == "class_level")
            {
                Creature self = scope.Self ?? throw new ExpressionException("class_level() needs a self creature, but none was given.", call.Column);
                string classId = Evaluate(call.Arguments[0]).Text;
                bool qualified = classId.Contains(':');
                IReadOnlyDictionary<Definition, int> classes = self.ClassLevels.Count > 0 || self.Class is null || self.Level is not int level
                    ? self.ClassLevels
                    : new Dictionary<Definition, int> { [self.Class] = level };
                foreach ((Definition characterClass, int classLevel) in classes)
                {
                    bool matches = qualified
                        ? string.Equals(characterClass.QualifiedId, classId, StringComparison.Ordinal)
                        : string.Equals(characterClass.Id, classId, StringComparison.Ordinal);
                    if (matches)
                    {
                        return Value.Of(classLevel);
                    }
                }

                return Value.Of(0m);
            }

            if (call.Function is "pool_current" or "pool_max")
            {
                Creature self = scope.Self ?? throw new ExpressionException($"{call.Function}() needs a self creature, but none was given.", call.Column);
                string poolId = Evaluate(call.Arguments[0]).Text;
                if (self.Pools.TryGetValue(poolId, out Combat.ResourcePoolValue? pool))
                {
                    return Value.Of(call.Function == "pool_current" ? pool.Current : pool.Max);
                }

                return Value.Of(0m);
            }

            if (call.Function is "skill_level" or "skill_tier")
            {
                Creature self = scope.Self ?? throw new ExpressionException($"{call.Function}() needs a self creature, but none was given.", call.Column);
                string skillId = Evaluate(call.Arguments[0]).Text;
                int colon = skillId.IndexOf(':');
                string localId = colon >= 0 ? skillId[(colon + 1)..] : skillId;
                if (self.RankedSkills.TryGetValue(localId, out Characters.RankedSkill? ranked)
                    || self.RankedSkills.TryGetValue(skillId, out ranked))
                {
                    return Value.Of(call.Function == "skill_level" ? ranked.Level : ranked.Tier);
                }

                return Value.Of(0m);
            }

            if (call.Function == "equipped")
            {
                Creature self = scope.Self ?? throw new ExpressionException("equipped() needs a self creature, but none was given.", call.Column);
                int count = self.Equipment.Copies.Count(item => new Run(evaluator, expression, scope with { Item = item }).Evaluate(call.Arguments[0]).Boolean);
                return Value.Of(count);
            }

            if (call.Function == "equipped_sum")
            {
                Creature self = scope.Self ?? throw new ExpressionException("equipped_sum() needs a self creature, but none was given.", call.Column);
                decimal total = 0m;
                foreach (Characters.ItemCopy item in self.Equipment.Copies)
                {
                    total = Add(total, new Run(evaluator, expression, scope with { Item = item }).Evaluate(call.Arguments[0]).Number, call.Column);
                }

                return Value.Of(total);
            }

            if (call.Function == "carried")
            {
                IEnumerable<Characters.ItemCopy> items = scope.PartyItems ?? throw new ExpressionException("carried() needs a running campaign's party items, but none were given.", call.Column);
                int count = items.Count(item => new Run(evaluator, expression, scope with { Item = item }).Evaluate(call.Arguments[0]).Boolean);
                return Value.Of(count);
            }

            if (call.Function == "party_count")
            {
                IEnumerable<Creature> members = scope.PartyMembers ?? throw new ExpressionException("party_count() needs a running campaign's active party, but none was given.", call.Column);
                int count = members.Count(member => new Run(evaluator, expression, scope with { Self = member }).Evaluate(call.Arguments[0]).Boolean);
                return Value.Of(count);
            }

            if (call.Function == "party_sum")
            {
                IEnumerable<Creature> members = scope.PartyMembers ?? throw new ExpressionException("party_sum() needs a running campaign's active party, but none were given.", call.Column);
                decimal total = 0m;
                foreach (Creature member in members)
                {
                    total = Add(total, new Run(evaluator, expression, scope with { Self = member }).Evaluate(call.Arguments[0]).Number, call.Column);
                }

                return Value.Of(total);
            }

            if (call.Function == "balance")
            {
                Creature self = scope.Self ?? throw new ExpressionException("balance() needs a self creature, but none was given.", call.Column);
                string currencyId = Evaluate(call.Arguments[0]).Text;
                int colon = currencyId.IndexOf(':');
                string localId = colon >= 0 ? currencyId[(colon + 1)..] : currencyId;
                return Value.Of(self.Balances.GetValueOrDefault(localId));
            }

            if (call.Function == "party_balance")
            {
                IEnumerable<Creature> members = scope.PartyMembers ?? throw new ExpressionException("party_balance() needs a running campaign's active party, but none were given.", call.Column);
                string currencyId = Evaluate(call.Arguments[0]).Text;
                int colon = currencyId.IndexOf(':');
                string localId = colon >= 0 ? currencyId[(colon + 1)..] : currencyId;
                decimal total = 0m;
                foreach (Creature member in members)
                {
                    total = Add(total, member.Balances.GetValueOrDefault(localId), call.Column);
                }

                return Value.Of(total);
            }

            if (call.Function == "party_size")
            {
                return scope.PartySize is int count
                    ? Value.Of(count)
                    : throw new ExpressionException("party_size() needs a running campaign, but no party was given.", call.Column);
            }

            if (call.Function == "party_facing")
            {
                return scope.PartyFacing is string facing
                    ? Value.Of(facing)
                    : throw new ExpressionException("party_facing() needs a running campaign, but no facing was given.", call.Column);
            }

            if (call.Function is "character_present" or "character_area" or "character_position" or "character_x" or "character_y")
            {
                Func<string, string?, (string AreaId, int X, int Y)?> locate = scope.LocateCharacter
                    ?? throw new ExpressionException($"{call.Function}() needs a running campaign, but no character lookup was given.", call.Column);
                string id = Evaluate(call.Arguments[0]).Text;
                if (call.Function == "character_present")
                {
                    string areaFilter = call.Arguments.Count == 2 ? Evaluate(call.Arguments[1]).Text : "";
                    return Value.Of(locate(id, areaFilter) is not null);
                }

                (string AreaId, int X, int Y)? located = locate(id, null);
                return call.Function switch
                {
                    "character_area" => Value.Of(located?.AreaId ?? ""),
                    "character_position" => Value.Of(located is (string _, int x, int y) ? $"{x},{y}" : ""),
                    "character_x" => Value.Of(located is (string _, int ax, int _) ? ax : -1),
                    _ => Value.Of(located is (string _, int _, int ay) ? ay : -1),
                };
            }

            if (call.Function is "owner_of" or "owned_by_party" or "owned_by_faction")
            {
                Func<string, string> ownerLookup = scope.OwnerOf
                    ?? throw new ExpressionException($"{call.Function}() needs a running campaign, but no ownership lookup was given.", call.Column);
                string target = Evaluate(call.Arguments[0]).Text;
                string resolvedOwner = ownerLookup(target);
                if (call.Function == "owner_of")
                {
                    return Value.Of(resolvedOwner);
                }

                if (call.Function == "owned_by_party")
                {
                    return Value.Of(string.Equals(resolvedOwner, "party", StringComparison.OrdinalIgnoreCase));
                }

                string faction = Evaluate(call.Arguments[1]).Text;
                bool matchesFaction = string.Equals(resolvedOwner, $"faction:{faction}", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(resolvedOwner, faction, StringComparison.OrdinalIgnoreCase);
                return Value.Of(matchesFaction);
            }

            if (call.Function == "witnesses")
            {
                Func<int, bool, int> countWitnesses = scope.CountWitnesses
                    ?? throw new ExpressionException("witnesses() needs a running campaign, but no witness lookup was given.", call.Column);
                int radius = Math.Max(0, (int)decimal.Truncate(Evaluate(call.Arguments[0]).Number));
                bool los = call.Arguments.Count < 2 || Evaluate(call.Arguments[1]).Boolean;
                return Value.Of(countWitnesses(radius, los));
            }

            if (call.Function == "in_sight")
            {
                Func<string, bool> inSight = scope.CharacterInSight
                    ?? throw new ExpressionException("in_sight() needs a running campaign, but no sight lookup was given.", call.Column);
                return Value.Of(inSight(Evaluate(call.Arguments[0]).Text));
            }

            if (call.Function is "memory" or "memory_flag" or "memory_note")
            {
                Func<string, string, Value?> memory = scope.Memory
                    ?? throw new ExpressionException($"{call.Function}() needs a running campaign, but no memory lookup was given.", call.Column);
                Value? found = memory(Evaluate(call.Arguments[0]).Text, Evaluate(call.Arguments[1]).Text);
                return call.Function switch
                {
                    "memory" => Value.Of(found is { Type: ExprType.Number } n ? n.Number : 0m),
                    "memory_flag" => Value.Of(found is { Type: ExprType.Boolean } b && b.Boolean),
                    _ => Value.Of(found is { Type: ExprType.Text } t ? t.Text : ""),
                };
            }

            if (call.Function is "script_state" or "script_number" or "script_flag")
            {
                Func<string, string, Value?> lookup = scope.ScriptState
                    ?? throw new ExpressionException($"{call.Function}() needs a running campaign, but no script state lookup was given.", call.Column);
                Value? found = lookup(Evaluate(call.Arguments[0]).Text, Evaluate(call.Arguments[1]).Text);
                return call.Function switch
                {
                    "script_number" => Value.Of(found is { Type: ExprType.Number } n ? n.Number : 0m),
                    "script_flag" => Value.Of(found is { Type: ExprType.Boolean } b && b.Boolean),
                    _ => Value.Of(found is Value v
                        ? v.Type switch
                        {
                            ExprType.Text => v.Text,
                            ExprType.Boolean => v.Boolean ? "true" : "false",
                            _ => v.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        }
                        : ""),
                };
            }

            if (call.Function is "map_get" or "map_has" or "map_count" or "bit_test" or "bit_count" or "bit_first")
            {
                string targetScope = Evaluate(call.Arguments[0]).Text;
                string stateName = Evaluate(call.Arguments[1]).Text;
                string? selfId = scope.Self?.CharacterId;
                return call.Function switch
                {
                    "map_get" => Value.Of((scope.KeyedMapGet ?? throw new ExpressionException("map_get() needs a running campaign.", call.Column))(
                        targetScope,
                        stateName,
                        Domains.KeyedState.NormalizeKey(Evaluate(call.Arguments[2])),
                        call.Arguments.Count == 4 ? Evaluate(call.Arguments[3]).Number : 0m,
                        selfId)),
                    "map_has" => Value.Of((scope.KeyedMapHas ?? throw new ExpressionException("map_has() needs a running campaign.", call.Column))(
                        targetScope,
                        stateName,
                        Domains.KeyedState.NormalizeKey(Evaluate(call.Arguments[2])),
                        selfId)),
                    "map_count" => Value.Of((scope.KeyedMapCount ?? throw new ExpressionException("map_count() needs a running campaign.", call.Column))(
                        targetScope,
                        stateName,
                        selfId)),
                    "bit_test" => Value.Of((scope.KeyedBitTest ?? throw new ExpressionException("bit_test() needs a running campaign.", call.Column))(
                        targetScope,
                        stateName,
                        (int)decimal.Truncate(Evaluate(call.Arguments[2]).Number),
                        selfId)),
                    "bit_count" => Value.Of((scope.KeyedBitCount ?? throw new ExpressionException("bit_count() needs a running campaign.", call.Column))(
                        targetScope,
                        stateName,
                        selfId)),
                    _ => Value.Of((scope.KeyedBitFirst ?? throw new ExpressionException("bit_first() needs a running campaign.", call.Column))(
                        targetScope,
                        stateName,
                        selfId)),
                };
            }

            if (call.Function == "fault_count")
            {
                Func<string?, int> countFaults = scope.FaultCount
                    ?? throw new ExpressionException("fault_count() needs a running campaign, but no fault lookup was given.", call.Column);
                string? filter = call.Arguments.Count == 1 ? Evaluate(call.Arguments[0]).Text : null;
                return Value.Of(countFaults(filter));
            }

            if (call.Function == "speaker_id")
            {
                return Value.Of(scope.SpeakerId ?? "");
            }

            if (call.Function == "speaker_faction")
            {
                return Value.Of(scope.SpeakerFaction ?? "");
            }

            if (call.Function == "speaker_party")
            {
                return Value.Of(scope.SpeakerParty ?? "");
            }

            if (call.Function == "speaker_attitude")
            {
                Func<string?, int> lookup = scope.SpeakerAttitude
                    ?? throw new ExpressionException("speaker_attitude() needs a running campaign, but no speaker attitude lookup was given.", call.Column);
                string? speakerId = call.Arguments.Count == 1 ? Evaluate(call.Arguments[0]).Text : null;
                return Value.Of((decimal)lookup(speakerId));
            }

            if (call.Function == "topic_asked")
            {
                Func<string, string?, bool> lookup = scope.TopicAsked
                    ?? throw new ExpressionException("topic_asked() needs a running campaign, but no topic lookup was given.", call.Column);
                string topic = Evaluate(call.Arguments[0]).Text;
                string? speakerId = call.Arguments.Count == 2 ? Evaluate(call.Arguments[1]).Text : null;
                return Value.Of(lookup(topic, speakerId));
            }

            if (call.Function == "topic_known")
            {
                Func<string, bool> lookup = scope.TopicKnown
                    ?? throw new ExpressionException("topic_known() needs a running campaign, but no known-topic lookup was given.", call.Column);
                return Value.Of(lookup(Evaluate(call.Arguments[0]).Text));
            }

            if (call.Function is "tile_at" or "tile_name_at")
            {
                Func<int, int, string?, (char Glyph, string Name)?> lookup = scope.TileAt
                    ?? throw new ExpressionException($"{call.Function}() needs a running campaign, but no tile lookup was given.", call.Column);
                int x = (int)decimal.Truncate(Evaluate(call.Arguments[0]).Number);
                int y = (int)decimal.Truncate(Evaluate(call.Arguments[1]).Number);
                string? areaId = call.Arguments.Count == 3 ? Evaluate(call.Arguments[2]).Text : null;
                (char Glyph, string Name)? found = lookup(x, y, areaId);
                return Value.Of(found is null ? "" : call.Function == "tile_at" ? found.Value.Glyph.ToString() : found.Value.Name);
            }

            if (call.Function is "tile_at_dir" or "tile_name_at_dir")
            {
                Func<string, int, (char Glyph, string Name)?> lookup = scope.TileAtDir
                    ?? throw new ExpressionException($"{call.Function}() needs a running campaign, but no directional tile lookup was given.", call.Column);
                string dir = Evaluate(call.Arguments[0]).Text;
                int dist = call.Arguments.Count == 2
                    ? Math.Max(0, (int)decimal.Truncate(Evaluate(call.Arguments[1]).Number))
                    : string.Equals(dir.Trim(), "here", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                (char Glyph, string Name)? found = lookup(dir, dist);
                return Value.Of(found is null ? "" : call.Function == "tile_at_dir" ? found.Value.Glyph.ToString() : found.Value.Name);
            }

            if (call.Function is "object_at" or "object_kind_at")
            {
                Func<int, int, string?, (string Id, string Kind)?> lookup = scope.ObjectAt
                    ?? throw new ExpressionException($"{call.Function}() needs a running campaign, but no board object lookup was given.", call.Column);
                int x = (int)decimal.Truncate(Evaluate(call.Arguments[0]).Number);
                int y = (int)decimal.Truncate(Evaluate(call.Arguments[1]).Number);
                string? areaId = call.Arguments.Count == 3 ? Evaluate(call.Arguments[2]).Text : null;
                (string Id, string Kind)? found = lookup(x, y, areaId);
                return Value.Of(found is null ? "" : call.Function == "object_at" ? found.Value.Id : found.Value.Kind);
            }

            if (call.Function == "object_has_tag")
            {
                Func<string, string, string?, bool> lookup = scope.ObjectHasTag
                    ?? throw new ExpressionException("object_has_tag() needs a running campaign, but no board object lookup was given.", call.Column);
                string id = Evaluate(call.Arguments[0]).Text;
                string tag = Evaluate(call.Arguments[1]).Text;
                string? areaId = call.Arguments.Count == 3 ? Evaluate(call.Arguments[2]).Text : null;
                return Value.Of(lookup(id, tag, areaId));
            }

            if (call.Function == "character_has_tag")
            {
                Func<string, string, bool> lookup = scope.CharacterHasTag
                    ?? throw new ExpressionException("character_has_tag() needs a running campaign, but no character lookup was given.", call.Column);
                string id = Evaluate(call.Arguments[0]).Text;
                string tag = Evaluate(call.Arguments[1]).Text;
                return Value.Of(lookup(id, tag));
            }

            if (call.Function == "object_state")
            {
                Func<string, string, string?, string> lookup = scope.ObjectStateValue
                    ?? throw new ExpressionException("object_state() needs a running campaign, but no board object lookup was given.", call.Column);
                string id = Evaluate(call.Arguments[0]).Text;
                string key = Evaluate(call.Arguments[1]).Text;
                string? areaId = call.Arguments.Count == 3 ? Evaluate(call.Arguments[2]).Text : null;
                return Value.Of(lookup(id, key, areaId));
            }

            if (call.Function == "attached_count")
            {
                Func<int> lookup = scope.AttachedCount
                    ?? throw new ExpressionException("attached_count() needs a running campaign, but no board attachment lookup was given.", call.Column);
                return Value.Of((decimal)lookup());
            }

            if (call.Function == "is_attached")
            {
                Func<string, bool> lookup = scope.IsAttached
                    ?? throw new ExpressionException("is_attached() needs a running campaign, but no board attachment lookup was given.", call.Column);
                return Value.Of(lookup(Evaluate(call.Arguments[0]).Text));
            }

            if (call.Function == "has_group")
            {
                Func<string, int, string?, int> lookup = scope.BoardGroupCount
                    ?? throw new ExpressionException("has_group() needs a running campaign, but no board group lookup was given.", call.Column);
                string filter = Evaluate(call.Arguments[0]).Text;
                int minSize = Math.Max(1, (int)decimal.Truncate(Evaluate(call.Arguments[1]).Number));
                string? areaId = call.Arguments.Count == 3 ? Evaluate(call.Arguments[2]).Text : null;
                return Value.Of(lookup(filter, minSize, areaId) > 0);
            }

            if (call.Function == "group_count")
            {
                Func<string, int, string?, int> lookup = scope.BoardGroupCount
                    ?? throw new ExpressionException("group_count() needs a running campaign, but no board group lookup was given.", call.Column);
                string filter = Evaluate(call.Arguments[0]).Text;
                int minSize = call.Arguments.Count >= 2 ? Math.Max(1, (int)decimal.Truncate(Evaluate(call.Arguments[1]).Number)) : 1;
                string? areaId = call.Arguments.Count == 3 ? Evaluate(call.Arguments[2]).Text : null;
                return Value.Of((decimal)lookup(filter, minSize, areaId));
            }

            if (call.Function == "largest_group")
            {
                Func<string, string?, int> lookup = scope.BoardLargestGroup
                    ?? throw new ExpressionException("largest_group() needs a running campaign, but no board group lookup was given.", call.Column);
                string filter = Evaluate(call.Arguments[0]).Text;
                string? areaId = call.Arguments.Count == 2 ? Evaluate(call.Arguments[1]).Text : null;
                return Value.Of((decimal)lookup(filter, areaId));
            }

            if (call.Function == "behavior_state")
            {
                Func<string, string> lookup = scope.BehaviorState
                    ?? throw new ExpressionException("behavior_state() needs a running campaign, but no character lookup was given.", call.Column);
                return Value.Of(lookup(Evaluate(call.Arguments[0]).Text));
            }

            if (call.Function == "balance_at")
            {
                Func<string, string, decimal> lookup = scope.BalanceAt
                    ?? throw new ExpressionException("balance_at() needs a running campaign, but no money lookup was given.", call.Column);
                return Value.Of(lookup(Evaluate(call.Arguments[0]).Text, Evaluate(call.Arguments[1]).Text));
            }

            if (call.Function == "spell_slots")
            {
                Creature self = scope.Self ?? throw new ExpressionException("spell_slots() needs a self creature, but none was given.", call.Column);
                decimal spellLevel = Evaluate(call.Arguments[0]).Number;
                decimal slots = 0;
                foreach ((Definition characterClass, int classLevel) in self.ClassLevels)
                {
                    if (spellLevel == decimal.Truncate(spellLevel) && spellLevel >= 1
                        && Characters.Character.SpellSlotsAt(characterClass, classLevel) is IReadOnlyList<int> row
                        && row.Count >= spellLevel)
                    {
                        slots += row[(int)spellLevel - 1];
                    }
                }

                return Value.Of(slots);
            }

            List<decimal> arguments = call.Arguments.Select(argument => Evaluate(argument).Number).ToList();
            return call.Function switch
            {
                "min" => Value.Of(arguments.Min()),
                "max" => Value.Of(arguments.Max()),
                "floor" => Value.Of(decimal.Floor(arguments[0])),
                "ceil" => Value.Of(decimal.Ceiling(arguments[0])),
                "abs" => Value.Of(Math.Abs(arguments[0])),
                "random_below" => Value.Of(RandomBelow(arguments[0], call.Column)),
                "roll_keep" => Value.Of(RollKeep(arguments[0], arguments[1], arguments[2], call.Column)),
                "roll_count" => Value.Of(RollCount(arguments[0], arguments[1], arguments[2], call.Column)),
                "roll_explode" => Value.Of(RollPool(call.Function, arguments[0], arguments[1], null, arguments[2], 0, call.Column)),
                "roll_fudge" => Value.Of(RollFudge(arguments[0], call.Column)),
                "roll_pool" => Value.Of(RollPool(call.Function, arguments[0], arguments[1], arguments[2], arguments[3], arguments[4], call.Column)),
                "roll" => Value.Of(RollDynamic(arguments[0], arguments[1], call.Column)),
                _ => throw new InvalidOperationException($"{call.Function}() is declared but nothing evaluates it."),
            };
        }

        private long RandomBelow(decimal max, int column)
        {
            if (max != decimal.Truncate(max) || max < 1 || max > int.MaxValue)
            {
                throw new ExpressionException($"random_below({max}) needs a whole number of 1 or more.", column);
            }

            if (evaluator.Dice is null)
            {
                throw new ExpressionException("This expression rolls dice, but no dice roller was given.", column);
            }

            return evaluator.Dice.Roll(1, (int)max) - 1;
        }

        private long RollDynamic(decimal count, decimal sides, int column, int? keep = null)
        {
            if (count != decimal.Truncate(count) || sides != decimal.Truncate(sides) || count < 0 || sides < 1 || count > int.MaxValue || sides > int.MaxValue)
            {
                string call = keep is null ? $"roll({count}, {sides})" : $"roll_keep({count}, {sides}, {keep})";
                throw new ExpressionException($"{call} needs a whole number of dice (0 or more) with a whole number of sides (1 or more).", column);
            }

            return count == 0 ? 0 : Roll((int)count, (int)sides, column, keep);
        }

        private long RollFudge(decimal count, int column)
        {
            if (count != decimal.Truncate(count) || count < 0 || count > int.MaxValue)
            {
                throw new ExpressionException($"roll_fudge({count}) needs a whole number of dice, 0 or more.", column);
            }

            if (evaluator.Dice is null)
            {
                throw new ExpressionException("This expression rolls dice, but no dice roller was given.", column);
            }

            return count == 0 ? 0 : evaluator.Dice.Fudge((int)count);
        }

        private long RollCount(decimal count, decimal sides, decimal atLeast, int column)
        {
            if (count != decimal.Truncate(count) || sides != decimal.Truncate(sides) || atLeast != decimal.Truncate(atLeast)
                || count < 0 || sides < 1 || count > int.MaxValue || sides > int.MaxValue || atLeast < int.MinValue || atLeast > int.MaxValue)
            {
                throw new ExpressionException($"roll_count({count}, {sides}, {atLeast}) needs whole numbers: dice 0 or more, sides 1 or more.", column);
            }

            if (evaluator.Dice is null)
            {
                throw new ExpressionException("This expression rolls dice, but no dice roller was given.", column);
            }

            return count == 0 ? 0 : evaluator.Dice.Count((int)count, (int)sides, (int)atLeast);
        }

        /// <summary>roll_explode (no at_least: a sum) and roll_pool; again below 2 would never stop rolling.</summary>
        private long RollPool(string function, decimal count, decimal sides, decimal? atLeast, decimal again, decimal cancel, int column)
        {
            decimal[] numbers = atLeast is decimal threshold ? [count, sides, threshold, again, cancel] : [count, sides, again];
            if (numbers.Any(number => number != decimal.Truncate(number) || number < int.MinValue || number > int.MaxValue)
                || count < 0 || sides < 1 || again < 2)
            {
                string arguments = string.Join(", ", numbers);
                throw new ExpressionException($"{function}({arguments}) needs whole numbers: dice 0 or more, sides 1 or more, and again 2 or more (a face of 1 rerolling would never stop).", column);
            }

            if (evaluator.Dice is null)
            {
                throw new ExpressionException("This expression rolls dice, but no dice roller was given.", column);
            }

            if (count == 0)
            {
                return 0;
            }

            int? rerolls = again <= sides ? (int)again : null;
            return atLeast is decimal at
                ? evaluator.Dice.Pool((int)count, (int)sides, (int)at, rerolls, cancel > 0 ? (int)cancel : null)
                : rerolls is int explode ? evaluator.Dice.Explode((int)count, (int)sides, explode) : evaluator.Dice.Roll((int)count, (int)sides);
        }

        private long RollKeep(decimal count, decimal sides, decimal keep, int column)
        {
            if (keep != decimal.Truncate(keep) || keep < 0 || keep > count)
            {
                throw new ExpressionException($"roll_keep({count}, {sides}, {keep}) needs a whole number to keep, from 0 to the number of dice.", column);
            }

            return RollDynamic(count, sides, column, (int)keep);
        }

        private long Roll(int count, int sides, int column, int? keep = null)
        {
            if (evaluator.Dice is null)
            {
                throw new ExpressionException("This expression rolls dice, but no dice roller was given.", column);
            }

            return evaluator.Dice.Roll(count, sides, keep ?? count);
        }

        private decimal ResolveSpellLevel(Definition? spell, Creature? self)
        {
            if (spell is null)
            {
                return 1m;
            }

            if (spell.Json.TryGetProperty("lists", out JsonElement lists) && lists.ValueKind == JsonValueKind.Object)
            {
                if (self is not null && self.ClassLevels.Count > 0)
                {
                    int? best = null;
                    foreach (JsonProperty entry in lists.EnumerateObject())
                    {
                        Definition cls = evaluator.Rules.Reference(spell, $"$.lists.{entry.Name}");
                        if (self.ClassLevels.ContainsKey(cls) && entry.Value.TryGetInt32(out int lvl))
                        {
                            best = best is int current ? Math.Min(current, lvl) : lvl;
                        }
                    }

                    if (best is int found)
                    {
                        return found;
                    }
                }

                foreach (JsonProperty entry in lists.EnumerateObject())
                {
                    if (entry.Value.TryGetInt32(out int lvl))
                    {
                        return lvl;
                    }
                }
            }

            if (spell.Json.TryGetProperty("tier", out JsonElement tierEl) && tierEl.TryGetInt32(out int tier))
            {
                return tier;
            }

            return 1m;
        }
    }
}
