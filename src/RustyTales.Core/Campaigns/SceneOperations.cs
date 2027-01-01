using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// Runs operations (scene effects, item uses, field spells, temple services,
/// step damage) on a party member or a creature, and the scope their
/// expressions read. Every domain that applies operations comes here.
/// </summary>
public sealed class SceneOperations(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    internal bool Apply(
        Definition owner,
        string operationsPath,
        JsonElement operations,
        Character character,
        int member,
        DiceRoller dice,
        List<PlayFact> facts,
        decimal? durationDays,
        Character? casterCharacter = null,
        int? casterMember = null,
        long? durationSteps = null,
        bool quietBasic = false,
        HeldItem? item = null,
        Domains.WorldSpellTarget? worldTarget = null,
        int spellPower = 1,
        int spellMaxPower = 1,
        Definition? spell = null)
    {
        Creature creature = character.ToLiveCreature();
        bool hasCaster = casterCharacter is not null;
        bool sameCharacter = hasCaster && ReferenceEquals(casterCharacter, character);
        Creature self = hasCaster
            ? (sameCharacter ? creature : casterCharacter!.ToLiveCreature())
            : creature;
        Creature? target = hasCaster ? creature : null;
        Character selfCharacter = casterCharacter ?? character;
        int selfMember = casterMember ?? member;
        Evaluator evaluator = new(Rules, dice);
        bool damagedNonCombat = AllOrNothing([character, selfCharacter], () => ApplySceneOperationList(
            owner,
            operationsPath,
            operations,
            character,
            member,
            creature,
            selfCharacter,
            selfMember,
            self,
            target,
            evaluator,
            dice,
            facts,
            durationDays,
            durationSteps,
            check: null,
            outer: null,
            quietBasic: quietBasic,
            item: item,
            worldTarget: worldTarget,
            spellPower: spellPower,
            spellMaxPower: spellMaxPower,
            spell: spell));
        Domains.Systemic.SystemicDomain.SyncClockIndex(State, character);
        if (hasCaster && !sameCharacter)
        {
            Domains.Systemic.SystemicDomain.SyncClockIndex(State, casterCharacter!);
        }

        NoteFalls(dice, facts);
        return damagedNonCombat && runner.PartyStatus.CheckNonCombatPartyDefeat(dice, facts);
    }

    /// <summary>
    /// Runs <paramref name="operations"/> for a campaign with no one in the party: those that work on the world do,
    /// and those that need a character (identify, alter_stat, alter_level) do nothing.
    /// </summary>
    internal void ApplyWithoutParty(Definition owner, string operationsPath, JsonElement operations, DiceRoller dice, List<PlayFact> facts)
    {
        Evaluator evaluator = new(Rules, dice);
        Creature nobody = new("campaign");
        ApplySceneOperationList(owner, operationsPath, operations, null, 0, nobody, null, 0, nobody, null, evaluator, dice, facts, null, null, check: null, outer: null, quietBasic: false);
    }

    // Whom the operations running now act on, who may have fallen once they are done.
    private readonly List<Character> _touched = [];
    private readonly HashSet<Character> _silentTouched = [];

    /// <summary>Raises who fell or died, once no operations are running that could still be taken back.</summary>
    private void NoteFalls(DiceRoller dice, List<PlayFact> facts)
    {
        if (_unsettled.Count > 0)
        {
            return;
        }

        List<Character> touched = _touched.Distinct().ToList();
        HashSet<Character> silentTouched = _silentTouched.Count > 0 ? [.. _silentTouched] : [];
        _touched.Clear();
        _silentTouched.Clear();
        runner.NoteFalls(touched, dice, facts, silentTouched.Count > 0 ? silentTouched : null);
    }

    // The characters operations running now act on, each as they were when those began or time last moved.
    private readonly List<Unsettled> _unsettled = [];

    /// <summary>
    /// Runs operations on characters. When they fail partway, what they did to those characters and to the party is
    /// taken back, except what stood before time moved in them (<see cref="Settle"/>). The party is in it whoever they
    /// act on, since items and money come from any member and go to any member.
    /// </summary>
    private bool AllOrNothing(IReadOnlyList<Character> characters, Func<bool> operations)
    {
        int outer = _unsettled.Count;
        int touchedBefore = _touched.Count;
        _touched.AddRange(characters);
        _unsettled.AddRange(characters.Concat(State.Party).Distinct().Select(character => new Unsettled(character, State.Inventory, runner.Fights.FighterOf(character))));
        try
        {
            bool result = operations();

            // Operations these ran inside can still fail, and take back someone only these reached.
            List<Unsettled> kept = outer == 0 ? [] : _unsettled.Skip(outer).Where(one => !_unsettled.Take(outer).Any(one.IsFor)).ToList();
            _unsettled.RemoveRange(outer, _unsettled.Count - outer);
            _unsettled.AddRange(kept);
            return result;
        }
        catch
        {
            // The last first, so that everyone ends as they were earliest.
            for (int index = _unsettled.Count - 1; index >= outer; index--)
            {
                _unsettled[index].TakeBack();
            }

            _unsettled.RemoveRange(outer, _unsettled.Count - outer);
            _touched.RemoveRange(touchedBefore, _touched.Count - touchedBefore);
            throw;
        }
    }

    /// <summary>Time that has moved can't be taken back, so neither can what stood while it did.</summary>
    private void Settle()
    {
        foreach (Unsettled one in _unsettled)
        {
            one.Settle();
        }
    }

    /// <summary>One character operations are changing, what they can reach in the shared pack, and the shape they have in a fight.</summary>
    private sealed class Unsettled
    {
        private readonly Character _live;
        private readonly Character _before;
        private readonly Pack _shared;
        private readonly Pack _sharedBefore = new();
        private readonly Combat.Combatant? _fighter;
        private Combat.CombatTransformRecord? _form;
        private Action? _restoreForm;

        public Unsettled(Character character, Pack shared, Combat.Combatant? fighter)
        {
            _live = character;
            _before = character.Copy();
            _shared = shared;
            _fighter = fighter;
            KeepRest();
        }

        public bool IsFor(Unsettled other) => ReferenceEquals(_live, other._live);

        public void Settle()
        {
            _live.CopyInto(_before);
            KeepRest();
        }

        private void KeepRest()
        {
            _sharedBefore.Replace(_shared);
            _form = _fighter?.ActiveTransform;
            _restoreForm = _form?.Remember();
        }

        public void TakeBack()
        {
            _before.CopyInto(_live);
            _shared.Replace(_sharedBefore);

            // A shape that ended while time moved stays ended.
            if (_form is not null && ReferenceEquals(_fighter!.ActiveTransform, _form))
            {
                _restoreForm!();
            }
        }
    }

    /// <summary>
    /// Executes a full ruleset <c>action</c> definition (check, outcomes, always, damage, damage_type,
    /// modifiers, armor absorption, and conditions) with <paramref name="attacker"/> as <c>self</c>,
    /// <paramref name="defender"/> as <c>target</c>, and optional <paramref name="weapon"/> as <c>item</c>/<c>use</c>.
    /// </summary>
    internal void ApplyCombatAction(
        Definition combatAction,
        Creature attacker,
        Character attackerChar,
        int attackerMember,
        ItemCopy? weapon,
        Creature defender,
        Character defenderChar,
        int defenderMember,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        bool damagedNonCombat = AllOrNothing(
            [attackerChar, defenderChar],
            () => ResolveCombatAction(combatAction, attacker, attackerChar, attackerMember, weapon, defender, defenderChar, defenderMember, dice, facts));
        Domains.Systemic.SystemicDomain.SyncClockIndex(State, defenderChar);
        if (!ReferenceEquals(attackerChar, defenderChar))
        {
            Domains.Systemic.SystemicDomain.SyncClockIndex(State, attackerChar);
        }

        NoteFalls(dice, facts);

        if (damagedNonCombat)
        {
            runner.PartyStatus.CheckNonCombatPartyDefeat(dice, facts);
        }
    }

    private bool ResolveCombatAction(
        Definition combatAction,
        Creature attacker,
        Character attackerChar,
        int attackerMember,
        ItemCopy? weapon,
        Creature defender,
        Character defenderChar,
        int defenderMember,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        Evaluator evaluator = new(Rules, dice);
        Dictionary<string, CompiledExpression>? useParams = null;
        if (weapon is not null && weapon.Item.Json.TryGetProperty("parameters", out JsonElement paramsEl) && paramsEl.ValueKind == JsonValueKind.Object)
        {
            useParams = new Dictionary<string, CompiledExpression>(StringComparer.Ordinal);
            foreach (JsonProperty prop in paramsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String
                    && Rules.TryExpression(weapon.Item, $"$.parameters.{prop.Name}", out CompiledExpression? expr))
                {
                    useParams[prop.Name] = expr!;
                }
            }
        }

        HeldItem? heldWeapon = weapon is null ? null : new HeldItem(() => weapon, _ => { }, weapon);
        CheckResult? checkResult = null;
        bool damagedNonCombat = false;
        if (combatAction.Json.TryGetProperty("check", out _))
        {
            Definition checkDef = Rules.Reference(combatAction, "$.check");
            int before = dice.Rolls.Count;
            decimal bonus = combatAction.Json.TryGetProperty("check_bonus", out _)
                ? CampaignRunner.Located(combatAction, "$.check_bonus", () => evaluator.Evaluate(
                    Rules.Expression(combatAction, "$.check_bonus"),
                    Scope(attacker, defender) with { Use = useParams, Item = weapon }).Number)
                : 0m;
            checkResult = CampaignRunner.Located(combatAction, "$.check", () => evaluator.Check(checkDef, attacker, defender, bonus));
            facts.Add(new SceneCheckFact(attackerMember, attackerChar.Name, checkDef.Name, checkResult)
            {
                Rolls = dice.Rolls.Skip(before).ToList(),
            });

            if (combatAction.Json.TryGetProperty("outcomes", out JsonElement outcomes))
            {
                string? chosenTier = outcomes.TryGetProperty(checkResult.Tier, out JsonElement tierOps)
                    ? checkResult.Tier
                    : outcomes.TryGetProperty(checkResult.Success ? "success" : "failure", out tierOps)
                        ? (checkResult.Success ? "success" : "failure")
                        : null;
                if (chosenTier is not null)
                {
                    damagedNonCombat |= ApplySceneOperationList(
                        combatAction,
                        $"$.outcomes.{chosenTier}",
                        tierOps,
                        defenderChar,
                        defenderMember,
                        defender,
                        attackerChar,
                        attackerMember,
                        attacker,
                        defender,
                        evaluator,
                        dice,
                        facts,
                        durationDays: null,
                        durationSteps: null,
                        check: checkResult,
                        outer: null,
                        quietBasic: false,
                        item: heldWeapon,
                        useParameters: useParams);
                }
            }
        }

        if (combatAction.Json.TryGetProperty("always", out JsonElement alwaysOps))
        {
            damagedNonCombat |= ApplySceneOperationList(
                combatAction,
                "$.always",
                alwaysOps,
                defenderChar,
                defenderMember,
                defender,
                attackerChar,
                attackerMember,
                attacker,
                defender,
                evaluator,
                dice,
                facts,
                durationDays: null,
                durationSteps: null,
                check: checkResult,
                outer: null,
                quietBasic: false,
                item: heldWeapon,
                useParameters: useParams);
        }

        return damagedNonCombat;
    }

    private bool ApplySceneOperationList(
        Definition owner,
        string operationsPath,
        JsonElement operations,
        Character? character,
        int member,
        Creature creature,
        Character? selfCharacter,
        int selfMember,
        Creature self,
        Creature? target,
        Evaluator evaluator,
        DiceRoller dice,
        List<PlayFact> facts,
        decimal? durationDays,
        long? durationSteps,
        CheckResult? check,
        CheckResult? outer,
        bool quietBasic,
        HeldItem? item = null,
        Domains.WorldSpellTarget? worldTarget = null,
        IReadOnlyDictionary<string, CompiledExpression>? useParameters = null,
        int spellPower = 1,
        int spellMaxPower = 1,
        Definition? spell = null)
    {
        Scope CurrentScope() => Scope(self, target) with { Check = check, Outer = outer, Item = item?.Seen, Use = useParameters, SpellPower = spellPower, SpellMaxPower = spellMaxPower, Spell = spell, ConditionValues = owner.Type == DefinitionTypes.Condition ? Evaluator.ConditionValuesOf(creature, owner) : null };

        // Later operations in the same list see what an earlier one changed on a character's sheet.
        void RefreshSheets()
        {
            character?.WriteSheet(creature);
            selfCharacter?.WriteSheet(self);
        }

        // An operation that scripts run too, its expressions worked out as this list's are.
        Domains.SharedOperation Shared(JsonElement operation, string path) => new(
            runner.Context(dice, facts),
            owner.Module,
            operation,
            field => CampaignRunner.Located(owner, $"{path}.{field}", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.{field}"), CurrentScope())),
            self.CharacterId);

        (Character? AffectedCharacter, int AffectedMember, Creature AffectedCreature) ResolveRecipient(JsonElement operation)
        {
            (bool hasExplicit, Character? explicitChar, int explicitMember) = ResolveExplicitMember(operation);
            if (hasExplicit && explicitChar is not null)
            {
                return (explicitChar, explicitMember, explicitChar.ToLiveCreature(explicitChar.Name));
            }

            bool targetsSelf = target is null
                || (operation.TryGetProperty("to", out JsonElement toEl) && toEl.GetString() == "self");
            return targetsSelf
                ? (selfCharacter, selfMember, self)
                : (character, member, creature);
        }

        (bool HasMember, Character? TargetedCharacter, int TargetedMember) ResolveExplicitMember(JsonElement operation, Func<Character, bool>? eligible = null)
        {
            if (!operation.TryGetProperty("member", out JsonElement memberEl) || memberEl.ValueKind == JsonValueKind.Null)
            {
                return (false, null, 0);
            }

            if (memberEl.ValueKind == JsonValueKind.Number && memberEl.TryGetInt32(out int slotNumber))
            {
                return slotNumber >= 1 && slotNumber <= State.Party.Count
                    ? (true, State.Party[slotNumber - 1], slotNumber)
                    : (true, null, 0);
            }

            if (memberEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(memberEl.GetString()))
            {
                return (true, null, 0);
            }

            string token = memberEl.GetString()!.Trim();
            if (string.Equals(token, "selected", StringComparison.OrdinalIgnoreCase))
            {
                if (State.Party.Count == 0)
                {
                    return (true, null, 0);
                }

                int selected = Math.Clamp(State.SelectedMember ?? 1, 1, State.Party.Count);
                return (true, State.Party[selected - 1], selected);
            }

            if (string.Equals(token, "random", StringComparison.OrdinalIgnoreCase))
            {
                if (State.Party.Count == 0)
                {
                    return (true, null, 0);
                }

                List<int> pool = [];
                for (int i = 0; i < State.Party.Count; i++)
                {
                    if (eligible is null || eligible(State.Party[i]))
                    {
                        pool.Add(i);
                    }
                }

                if (pool.Count == 0)
                {
                    pool.AddRange(Enumerable.Range(0, State.Party.Count));
                }

                int pickedIndex = pool[(int)dice.Roll(1, pool.Count) - 1];
                return (true, State.Party[pickedIndex], pickedIndex + 1);
            }

            if (string.Equals(token, "first_eligible", StringComparison.OrdinalIgnoreCase))
            {
                if (State.Party.Count == 0)
                {
                    return (true, null, 0);
                }

                for (int i = 0; i < State.Party.Count; i++)
                {
                    bool matches = eligible is not null ? eligible(State.Party[i]) : !State.Party[i].Durable.Dead;
                    if (matches)
                    {
                        return (true, State.Party[i], i + 1);
                    }
                }

                return (true, State.Party[0], 1);
            }

            if (int.TryParse(token, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedSlot)
                && parsedSlot >= 1 && parsedSlot <= State.Party.Count)
            {
                return (true, State.Party[parsedSlot - 1], parsedSlot);
            }

            for (int i = 0; i < State.Party.Count; i++)
            {
                if (string.Equals(State.Party[i].Id, token, StringComparison.OrdinalIgnoreCase))
                {
                    return (true, State.Party[i], i + 1);
                }
            }

            Character? outside = State.Characters.AllCharacters.Find(token);
            return outside is not null ? (true, outside, 0) : (true, null, 0);
        }

        bool damagedNonCombat = false;
        for (int index = 0; index < operations.GetArrayLength(); index++)
        {
            JsonElement operation = operations[index];
            string path = $"{operationsPath}[{index}]";
            string op = operation.GetProperty("op").GetString()!;
            int before = dice.Rolls.Count;
            switch (op)
            {
                case "damage":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition track = operation.TryGetProperty("track", out _)
                        ? Rules.Reference(owner, $"{path}.track")
                        : DefeatedRule.CombatTrack(Rules);
                    string? damageType = operation.TryGetProperty("damage_type", out JsonElement typeElement) ? typeElement.GetString() : null;
                    decimal rawAmount = CampaignRunner.Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    decimal amount = rawAmount;
                    if (damageType is not null && amount > 0)
                    {
                        amount = CampaignRunner.Located(owner, path, () => evaluator.AdjustDamage(affectedCreature, target is null ? null : self, damageType, amount));
                    }

                    bool explicitSilentDamage = operation.TryGetProperty("silent", out JsonElement dmgSilentEl) && dmgSilentEl.ValueKind == JsonValueKind.True;
                    if (affectedCharacter is not null)
                    {
                        if (explicitSilentDamage)
                        {
                            _silentTouched.Add(affectedCharacter);
                        }
                        else
                        {
                            _silentTouched.Remove(affectedCharacter);
                        }
                    }

                    bool silentDamage = explicitSilentDamage || !runner.IsNoticeable(affectedCharacter);
                    TrackOperations.TrackDamageResult damageResult = CampaignRunner.Located(owner, path, () => TrackOperations.DamageWithAbsorption(Rules, evaluator, affectedCreature, track, amount, damageType));
                    foreach ((Definition shieldTrack, decimal absorbedAmount, decimal shieldRemaining) in damageResult.Absorbed)
                    {
                        facts.Add(new SceneDamageFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, shieldTrack, absorbedAmount, shieldRemaining, damageType, Silent: silentDamage));
                    }

                    facts.Add(new SceneDamageFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, damageResult.PrimaryApplied, damageResult.PrimaryRemaining, damageType, Silent: silentDamage)
                    {
                        Rolls = dice.Rolls.Skip(before).ToList(),
                    });

                    // Unify creature damage with systemic stimulus delivery when damage_type names a declared stimulus.
                    if (damageType is not null && rawAmount > 0 && affectedCharacter is not null
                        && Rules.Find(Domains.Systemic.SystemicDefinitions.Stimulus, damageType, out _) is Definition stimDef
                        && Domains.Systemic.SystemicDomain.Find(State.Domains) is Domains.Systemic.SystemicRuntimeState systemicRuntime)
                    {
                        long nowMs = Domains.Systemic.StimulusEngine.CurrentGameMs(runner);
                        Domains.Systemic.StimulusEngine.DeliverStimulus(
                            runner,
                            stimDef,
                            rawAmount,
                            Conditions.EntityPlace.Character(affectedCharacter.Id),
                            null,
                            nowMs,
                            dice,
                            systemicRuntime.ClockIndex,
                            facts,
                            applyCreatureTrackDamage: false);
                    }

                    damagedNonCombat |= HurtsOutsideFight(affectedCharacter);
                    break;
                }
                case "heal":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition track = operation.TryGetProperty("track", out _)
                        ? Rules.Reference(owner, $"{path}.track")
                        : DefeatedRule.CombatTrack(Rules);
                    decimal amount = CampaignRunner.Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    bool silentHeal = (operation.TryGetProperty("silent", out JsonElement healSilentEl) && healSilentEl.ValueKind == JsonValueKind.True)
                        || !runner.IsNoticeable(affectedCharacter);
                    decimal applied = CampaignRunner.Located(owner, path, () => TrackOperations.Heal(evaluator, affectedCreature, track, amount));
                    if (!quietBasic)
                    {
                        facts.Add(new SceneHealFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, applied, affectedCreature.Track(track.Id).Current ?? 0, Silent: silentHeal)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "kill":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    bool silentKill = (operation.TryGetProperty("silent", out JsonElement killSilentEl) && killSilentEl.ValueKind == JsonValueKind.True)
                        || !runner.IsNoticeable(affectedCharacter);
                    if (!affectedCreature.Durable.Dead)
                    {
                        affectedCreature.Durable.Dead = true;
                        facts.Add(new SceneDeathFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, Revived: false, Silent: silentKill));
                        damagedNonCombat |= HurtsOutsideFight(affectedCharacter);
                    }

                    break;
                }
                case "revive":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    bool silentRevive = (operation.TryGetProperty("silent", out JsonElement reviveSilentEl) && reviveSilentEl.ValueKind == JsonValueKind.True)
                        || !runner.IsNoticeable(affectedCharacter);
                    Definition track = operation.TryGetProperty("track", out _)
                        ? Rules.Reference(owner, $"{path}.track")
                        : DefeatedRule.CombatTrack(Rules);
                    decimal amount = operation.TryGetProperty("amount", out _)
                        ? CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number)
                        : 1;
                    if (CampaignRunner.Located(owner, path, () => TrackOperations.Revive(evaluator, affectedCreature, track, amount)))
                    {
                        facts.Add(new SceneDeathFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, Revived: true, Silent: silentRevive)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "set_attitude":
                {
                    (Character? affectedCharacter, _, Creature affectedCreature) = ResolveRecipient(operation);
                    if ((affectedCharacter ?? State.Characters.AllCharacters.Find(affectedCreature.CharacterId ?? "")) is Character feeling
                        && Attitudes.Set(feeling, operation, self.CharacterId, id => State.Characters.AllCharacters.Find(id)?.Name) is AttitudeSetFact set)
                    {
                        facts.Add(set);
                    }

                    break;
                }
                case "set_track":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition track = operation.TryGetProperty("track", out _)
                        ? Rules.Reference(owner, $"{path}.track")
                        : DefeatedRule.CombatTrack(Rules);
                    decimal targetValue = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.value"), CurrentScope()).Number);
                    bool explicitSilentSetTrack = operation.TryGetProperty("silent", out JsonElement stSilentEl) && stSilentEl.ValueKind == JsonValueKind.True;
                    if (affectedCharacter is not null)
                    {
                        if (explicitSilentSetTrack)
                        {
                            _silentTouched.Add(affectedCharacter);
                        }
                        else
                        {
                            _silentTouched.Remove(affectedCharacter);
                        }
                    }

                    bool silentSetTrack = explicitSilentSetTrack || !runner.IsNoticeable(affectedCharacter);
                    decimal delta = CampaignRunner.Located(owner, path, () => TrackOperations.Set(evaluator, affectedCreature, track, targetValue));
                    decimal now = affectedCreature.Track(track.Id).Current ?? 0;
                    if (delta > 0 && !quietBasic)
                    {
                        facts.Add(new SceneHealFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, delta, now, Silent: silentSetTrack)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }
                    else if (delta < 0)
                    {
                        if (!quietBasic)
                        {
                            facts.Add(new SceneDamageFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, -delta, now, null, Silent: silentSetTrack)
                            {
                                Rolls = dice.Rolls.Skip(before).ToList(),
                            });
                        }

                        damagedNonCombat |= HurtsOutsideFight(affectedCharacter);
                    }

                    break;
                }
                case "apply_condition":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition condition = Rules.Reference(owner, $"{path}.condition");
                    long? emitInterval = Domains.Systemic.SystemicDefinitions.EmitIntervalMsOf(condition);
                    bool hasEmit = emitInterval is long iv && iv > 0 && Domains.Systemic.SystemicDefinitions.EmitsOf(condition).Count > 0;
                    long? defaultSystemicDur = Domains.Systemic.SystemicDefinitions.DefaultDurationMsOf(condition);
                    bool isSystemic = hasEmit
                        || Domains.Systemic.SystemicDefinitions.OnExpireOf(condition) is not null
                        || defaultSystemicDur is not null;
                    long systemicNowMs = State.Time.GameMs;

                    Conditions.ConditionExpiry expiry = Conditions.ConditionExpiry.Permanent;
                    if (operation.TryGetProperty("duration_ms", out _))
                    {
                        // Systemic conditions share the unified game clock with their pulse schedule (#12015);
                        // ordinary creature timers stay on the simulation clock.
                        decimal ms = CampaignRunner.Located(owner, $"{path}.duration_ms", () => Math.Max(0, evaluator.Evaluate(Rules.Expression(owner, $"{path}.duration_ms"), CurrentScope()).Number));
                        long deltaMs = (long)Math.Ceiling(ms);
                        expiry = isSystemic
                            ? Conditions.ConditionExpiry.SystemicGameMs(checked(systemicNowMs + deltaMs))
                            : Conditions.ConditionExpiry.GameMs(checked(State.Clock.PresentMs + deltaMs));
                    }
                    else if (operation.TryGetProperty("rounds", out _))
                    {
                        decimal rounds = CampaignRunner.Located(owner, $"{path}.rounds", () => Math.Max(0, evaluator.Evaluate(Rules.Expression(owner, $"{path}.rounds"), CurrentScope()).Number));
                        expiry = Conditions.ConditionExpiry.SystemicGameMs(checked(systemicNowMs + (long)Math.Ceiling(rounds * Combat.DefeatedRule.RoundMs(Rules)!.Value)));
                    }
                    else if (durationSteps is long steps)
                    {
                        expiry = Conditions.ConditionExpiry.Steps(checked(State.ElapsedSteps + steps));
                    }
                    else if (durationDays is decimal duration)
                    {
                        expiry = Conditions.ConditionExpiry.Days(checked(State.ElapsedDays + duration));
                    }
                    else if (isSystemic && defaultSystemicDur is long defDur)
                    {
                        expiry = Conditions.ConditionExpiry.SystemicGameMs(checked(systemicNowMs + defDur));
                    }

                    long? nextEmit = hasEmit ? checked(systemicNowMs + emitInterval!.Value) : null;
                    Dictionary<string, decimal>? given = operation.TryGetProperty("values", out JsonElement valuesEl)
                        ? valuesEl.EnumerateObject().ToDictionary(value => value.Name, value => CampaignRunner.Located(owner, $"{path}.values.{value.Name}", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.values.{value.Name}"), CurrentScope()).Number))
                        : null;
                    affectedCreature.ActiveConditions.Apply(condition, expiry, given, nextEmit, replaceValues: true, replaceExpiry: true);

                    facts.Add(new SceneConditionFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, condition.Name, true)
                    {
                        Rolls = dice.Rolls.Skip(before).ToList(),
                    });
                    break;
                }
                case "remove_condition":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition condition = Rules.Reference(owner, $"{path}.condition");
                    if (affectedCreature.ActiveConditions.Remove(condition) && !quietBasic)
                    {
                        facts.Add(new SceneConditionFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, condition.Name, false)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "clear_conditions":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    HashSet<string>? keepTags = ReadStringSet(operation, "keep_tags");
                    HashSet<string>? onlyTags = ReadStringSet(operation, "only_tags");
                    List<Definition> active = affectedCreature.ActiveConditions.Definitions.ToList();
                    foreach (Definition cond in active)
                    {
                        HashSet<string>? tags = Rules.Tags.GetValueOrDefault(cond);
                        if (keepTags is not null && tags is not null && tags.Overlaps(keepTags))
                        {
                            continue;
                        }

                        if (onlyTags is not null && (tags is null || !tags.Overlaps(onlyTags)))
                        {
                            continue;
                        }

                        if (affectedCreature.ActiveConditions.Remove(cond) && !quietBasic)
                        {
                            facts.Add(new SceneConditionFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, cond.Name, false));
                        }
                    }

                    break;
                }
                case "identify":
                {
                    if (ResolveRecipient(operation).AffectedCharacter is Character affectedCharacter)
                    {
                        IdentifyCharacterItems(affectedCharacter, affectedCharacter.Name, facts);
                    }

                    break;
                }
                case "uncurse":
                {
                    if (ResolveRecipient(operation).AffectedCharacter is Character affectedCharacter)
                    {
                        UncurseCharacterItems(affectedCharacter, affectedCharacter.Name, facts);
                    }

                    break;
                }
                case "advance_time":
                {
                    if (Domains.ClockDomain.AdvanceTimeBy(Shared(operation, path), out long deltaGameMs) is string clockRefusal)
                    {
                        facts.Add(new RefusedFact(clockRefusal));
                        break;
                    }

                    string reason = operation.TryGetProperty("reason", out JsonElement rEl) && !string.IsNullOrWhiteSpace(rEl.GetString())
                        ? rEl.GetString()!
                        : "event";
                    if (deltaGameMs > 0)
                    {
                        // Timers that earlier operations of this list set are due in the jump too.
                        if (character is not null)
                        {
                            Domains.Systemic.SystemicDomain.SyncClockIndex(State, character);
                        }

                        if (selfCharacter is not null && !ReferenceEquals(selfCharacter, character))
                        {
                            Domains.Systemic.SystemicDomain.SyncClockIndex(State, selfCharacter);
                        }

                        Settle();
                        runner.JumpTime(deltaGameMs, reason, dice, facts, emitFact: true);
                        Settle();
                    }

                    break;
                }
                case "journal_entry":
                {
                    string text = operation.GetProperty("text").GetString()!;
                    string category = operation.TryGetProperty("category", out JsonElement catEl) && !string.IsNullOrWhiteSpace(catEl.GetString())
                        ? catEl.GetString()!
                        : "history";
                    string? title = operation.TryGetProperty("title", out JsonElement titleEl) && !string.IsNullOrWhiteSpace(titleEl.GetString())
                        ? titleEl.GetString()
                        : null;
                    runner.RecordHistory(text, category, title, facts);
                    break;
                }
                case "give_item":
                {
                    Definition itemDef = Rules.Reference(owner, $"{path}.item");
                    int count = operation.TryGetProperty("count", out _)
                        ? Math.Max(0, (int)Math.Floor(CampaignRunner.Located(owner, $"{path}.count", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.count"), CurrentScope()).Number)))
                        : 1;
                    string? ownerStamp = operation.TryGetProperty("owner", out JsonElement ownEl) && ownEl.ValueKind == JsonValueKind.String
                        ? ownEl.GetString()
                        : null;
                    string? customName = operation.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString()
                        : null;
                    string? customUnknownName = operation.TryGetProperty("unknown_name", out JsonElement unkEl) && unkEl.ValueKind == JsonValueKind.String
                        ? unkEl.GetString()
                        : null;
                    decimal? customCost = null;
                    if (operation.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind == JsonValueKind.Number && costEl.TryGetDecimal(out decimal parsedCost))
                    {
                        if (parsedCost < 0m)
                        {
                            facts.Add(new RefusedFact("give_item cost must be nonnegative."));
                            break;
                        }

                        customCost = parsedCost;
                    }

                    decimal? customWeight = null;
                    if (operation.TryGetProperty("weight", out JsonElement weightEl) && weightEl.ValueKind == JsonValueKind.Number && weightEl.TryGetDecimal(out decimal parsedWeight))
                    {
                        if (parsedWeight < 0m)
                        {
                            facts.Add(new RefusedFact("give_item weight must be nonnegative."));
                            break;
                        }

                        customWeight = parsedWeight;
                    }

                    Dictionary<string, Kernel.Expressions.Value>? customProps = null;
                    if (operation.TryGetProperty("props", out JsonElement propsEl) && propsEl.ValueKind == JsonValueKind.Object)
                    {
                        customProps = new Dictionary<string, Kernel.Expressions.Value>(StringComparer.Ordinal);
                        foreach (JsonProperty prop in propsEl.EnumerateObject())
                        {
                            if (ItemStates.ReadScalar(prop.Value) is Kernel.Expressions.Value scalar)
                            {
                                customProps[prop.Name] = scalar;
                            }
                        }
                    }

                    List<string>? customSpells = null;
                    if (operation.TryGetProperty("spells", out JsonElement spellsEl) && spellsEl.ValueKind == JsonValueKind.Array)
                    {
                        customSpells = [];
                        int si = 0;
                        foreach (JsonElement spellEntry in spellsEl.EnumerateArray())
                        {
                            Definition? resolvedSpell = Rules.TryReference(owner, $"{path}.spells[{si}]")
                                ?? (spellEntry.ValueKind == JsonValueKind.String ? Rules.Find(DefinitionTypes.Spell, spellEntry.GetString()!, out _) : null);
                            if (resolvedSpell is not null)
                            {
                                customSpells.Add(resolvedSpell.QualifiedId);
                            }

                            si++;
                        }
                    }

                    bool? identifiedShorthand = operation.TryGetProperty("identified", out JsonElement idShortEl) && idShortEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? idShortEl.GetBoolean()
                        : null;
                    bool? cursedShorthand = operation.TryGetProperty("cursed", out JsonElement curShortEl) && curShortEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? curShortEl.GetBoolean()
                        : null;
                    int? chargesShorthand = operation.TryGetProperty("charges", out JsonElement chShortEl) && chShortEl.ValueKind == JsonValueKind.Number && chShortEl.TryGetInt32(out int chVal)
                        ? chVal
                        : null;
                    int? levelShorthand = operation.TryGetProperty("level", out JsonElement lvlShortEl) && lvlShortEl.ValueKind == JsonValueKind.Number && lvlShortEl.TryGetInt32(out int lvlVal)
                        ? lvlVal
                        : null;
                    bool hasStateOverrides = operation.TryGetProperty("state", out JsonElement stateMap) && stateMap.ValueKind == JsonValueKind.Object;
                    bool silent = operation.TryGetProperty("silent", out JsonElement silentEl) && silentEl.ValueKind == JsonValueKind.True;

                    string? holderSpec = null;
                    bool blankDestination = false;
                    if (operation.TryGetProperty("place", out JsonElement putEl) && putEl.ValueKind != JsonValueKind.Null)
                    {
                        string? rawPlace = putEl.ValueKind == JsonValueKind.String ? putEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(rawPlace))
                        {
                            blankDestination = true;
                        }
                        else
                        {
                            holderSpec = rawPlace.Trim();
                        }
                    }
                    else if (operation.TryGetProperty("to", out JsonElement toEl) && toEl.ValueKind != JsonValueKind.Null)
                    {
                        string? rawTo = toEl.ValueKind == JsonValueKind.String ? toEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(rawTo))
                        {
                            blankDestination = true;
                        }
                        else
                        {
                            string trimmedTo = rawTo.Trim();
                            if (string.Equals(trimmedTo, "target", StringComparison.OrdinalIgnoreCase))
                            {
                                if (worldTarget is { Kind: Domains.WorldTargetKind.Object or Domains.WorldTargetKind.Character })
                                {
                                    holderSpec = "target";
                                }
                            }
                            else if (!string.Equals(trimmedTo, "self", StringComparison.OrdinalIgnoreCase))
                            {
                                holderSpec = trimmedTo;
                            }
                        }
                    }

                    if (blankDestination)
                    {
                        facts.Add(new RefusedFact("give_item destination ('to' or 'place') cannot be blank."));
                        break;
                    }

                    Domains.Goods? goodsHolder = null;
                    Domains.ItemDestination? itemDest = null;
                    bool isPartyPackDest = false;
                    if (holderSpec is not null)
                    {
                        if (string.Equals(holderSpec, "own", StringComparison.OrdinalIgnoreCase))
                        {
                            goodsHolder = GoodsAt(holderSpec, facts);
                            if (goodsHolder is null)
                            {
                                break;
                            }
                        }
                        else if (!Domains.ItemPlaces.TryFindDestination(runner, State.Area, worldTarget, holderSpec, facts, out Domains.ItemDestination resolvedDest))
                        {
                            break;
                        }
                        else
                        {
                            itemDest = resolvedDest;
                            isPartyPackDest = string.Equals(holderSpec, "pack", StringComparison.OrdinalIgnoreCase)
                                || holderSpec.StartsWith("pack:", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(holderSpec, $"party:{State.Characters.Id}", StringComparison.OrdinalIgnoreCase);
                        }
                    }

                    List<ItemCopy> created = new(count);
                    for (int n = 0; n < count; n++)
                    {
                        ItemCopy copy = new(
                            itemDef,
                            owner: string.IsNullOrWhiteSpace(ownerStamp) || string.Equals(ownerStamp, "none", StringComparison.OrdinalIgnoreCase) ? null : ownerStamp,
                            inscribedSpells: customSpells,
                            customName: customName,
                            customUnknownName: customUnknownName,
                            customCost: customCost,
                            customWeight: customWeight,
                            props: customProps);

                        if (hasStateOverrides)
                        {
                            Scope stateScope = CurrentScope();
                            foreach (JsonProperty prop in stateMap.EnumerateObject())
                            {
                                Kernel.Expressions.Value val = CampaignRunner.Located(owner, $"{path}.state.{prop.Name}", () =>
                                    evaluator.Evaluate(Rules.Expression(owner, $"{path}.state.{prop.Name}"), stateScope));
                                if (copy.Carries(prop.Name))
                                {
                                    copy = copy.With(prop.Name, val);
                                }
                            }
                        }

                        if (identifiedShorthand is bool idFlag && copy.Carries(ItemStates.Identified))
                        {
                            copy = copy.WithIdentified(idFlag);
                        }

                        if (cursedShorthand is bool curFlag && copy.Carries(ItemStates.Cursed))
                        {
                            copy = copy.WithCursed(curFlag);
                        }

                        if (chargesShorthand is int chCount && copy.Carries(ItemStates.Charges))
                        {
                            copy = copy.WithCharges(chCount);
                        }

                        if (levelShorthand is int lvlCount && copy.Carries(ItemStates.Level))
                        {
                            copy = copy.With(ItemStates.Level, Kernel.Expressions.Value.Of(lvlCount));
                        }

                        created.Add(copy);
                    }

                    if (goodsHolder is not null)
                    {
                        foreach (ItemCopy copy in created)
                        {
                            goodsHolder.Put(copy, runner);
                        }

                        Domains.Systemic.SystemicDomain.MarkClockIndexDirty(State);
                        break;
                    }

                    if (itemDest is Domains.ItemDestination dest)
                    {
                        if (created.Count > 0 && !dest.CanAccept(created, facts))
                        {
                            break;
                        }

                        int placed = 0;
                        foreach (ItemCopy copy in created)
                        {
                            if (!dest.TryAdd(copy, facts))
                            {
                                break;
                            }

                            placed++;
                        }

                        if (placed > 0)
                        {
                            Domains.Systemic.SystemicDomain.MarkClockIndexDirty(State);
                            if (dest.FloorArea is Definition floorArea)
                            {
                                runner.Puzzles.SyncWeightedTriggers(floorArea, dice, facts);
                            }

                            if (isPartyPackDest && !silent)
                            {
                                facts.Add(new TextFact($"Received {placed}x {created[placed - 1].DisplayName}."));
                            }
                        }

                        break;
                    }

                    (bool hasExplicitItemMember, Character? explicitItemRecipient, _) = ResolveExplicitMember(operation);
                    if (hasExplicitItemMember && explicitItemRecipient is null)
                    {
                        facts.Add(new RefusedFact("give_item could not resolve the targeted member."));
                        break;
                    }

                    Character? recipient = explicitItemRecipient ?? ResolveRecipient(operation).AffectedCharacter ?? State.Party.FirstOrDefault();
                    Pack targetPack = recipient is null ? State.Inventory : runner.Packs.PackOf(State, recipient);
                    foreach (ItemCopy copy in created)
                    {
                        targetPack.AddRect(copy, runner.Packs.Columns, runner.Packs.Spaces);
                    }

                    if (created.Count > 0 && !silent)
                    {
                        string text = explicitItemRecipient is not null
                            ? $"{explicitItemRecipient.Name} receives {created.Count}x {created[^1].DisplayName}."
                            : $"Received {created.Count}x {created[^1].DisplayName}.";
                        facts.Add(new TextFact(text));
                    }

                    break;
                }
                case "take_item":
                {
                    bool silent = operation.TryGetProperty("silent", out JsonElement takeSilentEl) && takeSilentEl.ValueKind == JsonValueKind.True;
                    if (operation.TryGetProperty("place", out JsonElement placeEl) && placeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(placeEl.GetString()))
                    {
                        string placeKey = placeEl.GetString()!;
                        Conditions.ResolvedItemPlace? resolved = Conditions.ItemPlaceResolver.TryResolve(runner, placeKey);
                        if (resolved is null)
                        {
                            facts.Add(new RefusedFact($"No item copy was found at place '{placeKey}'."));
                            break;
                        }

                        if (operation.TryGetProperty("item", out _))
                        {
                            Definition expectedItem = Rules.Reference(owner, $"{path}.item");
                            if (resolved.Copy.Item != expectedItem)
                            {
                                facts.Add(new RefusedFact($"Item at place '{placeKey}' is {resolved.Copy.DisplayName}, not {expectedItem.Name}."));
                                break;
                            }
                        }

                        string takenName = resolved.Copy.DisplayName;
                        resolved.Take();
                        if (resolved.Place.Kind == Conditions.EntityPlaceKind.FloorItem)
                        {
                            Definition floorArea = !string.IsNullOrEmpty(resolved.Place.AreaId)
                                && Rules.Find(DefinitionTypes.Area, resolved.Place.AreaId, out _) is Definition resolvedArea
                                    ? resolvedArea
                                    : State.Area;
                            runner.Puzzles.SyncWeightedTriggers(floorArea, dice, facts);
                        }

                        if (!silent)
                        {
                            facts.Add(new TextFact($"Consumed 1x {takenName}."));
                        }

                        break;
                    }

                    Definition itemDef = Rules.Reference(owner, $"{path}.item");
                    int count = operation.TryGetProperty("count", out _)
                        ? Math.Max(0, (int)Math.Floor(CampaignRunner.Located(owner, $"{path}.count", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.count"), CurrentScope()).Number)))
                        : 1;
                    Character? recipient = ResolveRecipient(operation).AffectedCharacter;
                    if (PackRules.Take(State, itemDef, count, recipient) is string refused)
                    {
                        facts.Add(new RefusedFact(refused));
                        break;
                    }

                    if (count > 0 && !silent)
                    {
                        facts.Add(new TextFact($"Consumed {count}x {itemDef.Name}."));
                    }

                    break;
                }
                case "inscribe_spell":
                {
                    Definition? spellDef = Rules.TryReference(owner, $"{path}.spell");
                    if (spellDef is null
                        && operation.TryGetProperty("spell", out JsonElement spellEl)
                        && spellEl.ValueKind == JsonValueKind.String)
                    {
                        spellDef = Rules.Find(DefinitionTypes.Spell, spellEl.GetString()!, out _);
                    }

                    if (spellDef is null)
                    {
                        facts.Add(new RefusedFact("inscribe_spell references an unknown spell."));
                        break;
                    }

                    Definition? bookDef = Rules.TryReference(owner, $"{path}.item");
                    if (bookDef is null
                        && operation.TryGetProperty("item", out JsonElement itemEl)
                        && itemEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(itemEl.GetString()))
                    {
                        bookDef = Rules.Find(DefinitionTypes.Item, itemEl.GetString()!, out _);
                    }

                    Character? recipient = ResolveRecipient(operation).AffectedCharacter ?? State.Party.FirstOrDefault();
                    if (Domains.SpellAccess.Inscribe(Rules, State, recipient, bookDef, spellDef, facts) is string inscribeRefusal)
                    {
                        facts.Add(new RefusedFact(inscribeRefusal));
                    }

                    break;
                }
                case "set_palette":
                {
                    (Character? painted, int paintedMember, _) = ResolveRecipient(operation);
                    if (painted is null)
                    {
                        break;
                    }

                    Dictionary<string, string> colors = new(StringComparer.Ordinal);
                    foreach (JsonProperty zone in operation.GetProperty("palette").EnumerateObject())
                    {
                        colors[zone.Name] = zone.Value.GetString()!;
                    }

                    bool clear = operation.TryGetProperty("clear", out JsonElement clearEl) && clearEl.GetBoolean();
                    List<ModuleDiagnostic> problems = [];
                    if (CharacterFigure.SetPalette(painted, colors, clear, problems))
                    {
                        facts.Add(new ScenePaletteSetFact(paintedMember, painted.Name, painted.Look?.Colors ?? FigurePalette.Empty));
                    }

                    break;
                }
                case "clear_inventory":
                {
                    string scope = operation.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String
                        ? scEl.GetString()!.Trim().ToLowerInvariant()
                        : "all";
                    HashSet<string>? keepTags = ReadStringSet(operation, "keep_tags");
                    HashSet<Definition>? keepItems = null;
                    if (operation.TryGetProperty("keep_items", out JsonElement keepItemsEl) && keepItemsEl.ValueKind == JsonValueKind.Array)
                    {
                        keepItems = [];
                        for (int ki = 0; ki < keepItemsEl.GetArrayLength(); ki++)
                        {
                            if (Rules.TryReference(owner, $"{path}.keep_items[{ki}]") is Definition keepDef)
                            {
                                keepItems.Add(keepDef);
                            }
                        }
                    }

                    bool ShouldKeep(ItemCopy copy)
                    {
                        if (keepItems is not null && keepItems.Contains(copy.Item))
                        {
                            return true;
                        }

                        if (keepTags is not null && Rules.Tags.TryGetValue(copy.Item, out HashSet<string>? itemTags) && itemTags.Overlaps(keepTags))
                        {
                            return true;
                        }

                        return false;
                    }

                    Character? recipient = ResolveRecipient(operation).AffectedCharacter;
                    bool clearEquipment = scope is "equipment" or "all";
                    bool clearPack = scope is "pack" or "all";
                    if (clearEquipment && recipient is not null)
                    {
                        List<ItemCopy> keptEquip = recipient.Equipment.Copies.Where(ShouldKeep).ToList();
                        recipient.Equipment.Replace(keptEquip);
                    }

                    if (clearPack)
                    {
                        if (recipient is not null)
                        {
                            FilterPackInPlace(recipient.Pack, ShouldKeep);
                        }

                        if (recipient is null ? runner.Packs.Shared : runner.Packs.SharesIn(State, recipient))
                        {
                            FilterPackInPlace(State.Inventory, ShouldKeep);
                        }
                    }

                    break;
                }
                case "remove_random_items":
                {
                    string scope = operation.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String
                        ? scEl.GetString()!.Trim().ToLowerInvariant()
                        : "pack";
                    bool silent = operation.TryGetProperty("silent", out JsonElement silentEl) && silentEl.ValueKind == JsonValueKind.True;
                    bool includeShared = operation.TryGetProperty("include_shared_pack", out JsonElement sharedEl) && sharedEl.ValueKind == JsonValueKind.True;
                    HashSet<string>? keepTags = ReadStringSet(operation, "keep_tags");
                    HashSet<Definition>? keepItems = null;
                    if (operation.TryGetProperty("keep_items", out JsonElement keepItemsEl) && keepItemsEl.ValueKind == JsonValueKind.Array)
                    {
                        keepItems = [];
                        for (int ki = 0; ki < keepItemsEl.GetArrayLength(); ki++)
                        {
                            Definition? keepDef = Rules.TryReference(owner, $"{path}.keep_items[{ki}]")
                                ?? (keepItemsEl[ki].ValueKind == JsonValueKind.String
                                    ? Rules.Find(DefinitionTypes.Item, keepItemsEl[ki].GetString()!, out _)
                                    : null);
                            if (keepDef is not null)
                            {
                                keepItems.Add(keepDef);
                            }
                        }
                    }

                    int? maxCount = null;
                    if (operation.TryGetProperty("max_count", out _))
                    {
                        maxCount = Math.Max(0, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.max_count", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.max_count"), CurrentScope()).Number)));
                    }

                    (bool hasExplicitMember, Character? explicitTarget, _) = ResolveExplicitMember(operation);
                    if (hasExplicitMember && explicitTarget is null)
                    {
                        facts.Add(new RefusedFact("remove_random_items could not resolve the targeted member."));
                        break;
                    }

                    Character? recipient = explicitTarget ?? ResolveRecipient(operation).AffectedCharacter;
                    if (recipient is null || maxCount == 0)
                    {
                        break;
                    }

                    CompiledExpression chanceExpr = Rules.Expression(owner, $"{path}.chance");
                    CompiledExpression? rollExpr = operation.TryGetProperty("roll", out _) ? Rules.Expression(owner, $"{path}.roll") : null;
                    CompiledExpression? whenExpr = operation.TryGetProperty("when", out _) ? Rules.Expression(owner, $"{path}.when") : null;

                    bool ShouldRemove(ItemCopy copy, ref int removedSoFar)
                    {
                        if (maxCount is int cap && removedSoFar >= cap)
                        {
                            return false;
                        }

                        if (keepItems is not null && keepItems.Contains(copy.Item))
                        {
                            return false;
                        }

                        if (keepTags is not null && Rules.Tags.TryGetValue(copy.Item, out HashSet<string>? itemTags) && itemTags.Overlaps(keepTags))
                        {
                            return false;
                        }

                        Scope itemScope = CurrentScope() with { Item = copy };
                        if (whenExpr is not null && !CampaignRunner.Located(owner, $"{path}.when", () => evaluator.Evaluate(whenExpr, itemScope).Boolean))
                        {
                            return false;
                        }

                        decimal threshold = CampaignRunner.Located(owner, $"{path}.chance", () => evaluator.Evaluate(chanceExpr, itemScope).Number);
                        decimal rolled = rollExpr is not null
                            ? CampaignRunner.Located(owner, $"{path}.roll", () => evaluator.Evaluate(rollExpr, itemScope).Number)
                            : dice.Roll(1, 100);
                        if (threshold > 0m && rolled <= threshold)
                        {
                            removedSoFar++;
                            return true;
                        }

                        return false;
                    }

                    int removedCount = 0;
                    List<string> removedNames = [];
                    bool checkPack = scope is "pack" or "all";
                    bool checkEquipment = scope is "equipment" or "all";

                    if (checkPack)
                    {
                        List<int> packRemove = [];
                        for (int i = 0; i < recipient.Pack.CopyCells.Count; i++)
                        {
                            if (recipient.Pack.CopyCells[i] is ItemCopy copy && ShouldRemove(copy, ref removedCount))
                            {
                                packRemove.Add(i);
                                removedNames.Add(copy.DisplayName);
                            }
                        }

                        for (int i = packRemove.Count - 1; i >= 0; i--)
                        {
                            recipient.Pack.RemoveAt(packRemove[i]);
                        }

                        if (includeShared && runner.Packs.SharesIn(State, recipient))
                        {
                            List<int> sharedRemove = [];
                            for (int i = 0; i < State.Inventory.CopyCells.Count; i++)
                            {
                                if (State.Inventory.CopyCells[i] is ItemCopy copy && ShouldRemove(copy, ref removedCount))
                                {
                                    sharedRemove.Add(i);
                                    removedNames.Add(copy.DisplayName);
                                }
                            }

                            for (int i = sharedRemove.Count - 1; i >= 0; i--)
                            {
                                State.Inventory.RemoveAt(sharedRemove[i]);
                            }
                        }
                    }

                    if (checkEquipment)
                    {
                        List<ItemCopy> keptEquip = [];
                        foreach (ItemCopy copy in recipient.Equipment.Copies)
                        {
                            if (ShouldRemove(copy, ref removedCount))
                            {
                                removedNames.Add(copy.DisplayName);
                            }
                            else
                            {
                                keptEquip.Add(copy);
                            }
                        }

                        if (keptEquip.Count != recipient.Equipment.Copies.Count)
                        {
                            recipient.Equipment.Replace(keptEquip);
                        }
                    }

                    if (removedNames.Count > 0 && !silent)
                    {
                        facts.Add(new TextFact($"{recipient.Name} loses {string.Join(", ", removedNames)}."));
                    }

                    RefreshSheets();
                    break;
                }
                case "give_currency":
                {
                    Definition currencyDef = Rules.Reference(owner, $"{path}.currency");
                    decimal amount = Math.Max(0m, CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    if (operation.TryGetProperty("place", out JsonElement kept))
                    {
                        PayAt(kept.GetString()!, currencyDef, amount, facts);
                    }
                    else if (amount > 0m && State.Party.Count > 0)
                    {
                        (bool hasExplicitCurrencyMember, Character? explicitRecipient, _) = ResolveExplicitMember(operation);
                        if (hasExplicitCurrencyMember && explicitRecipient is null)
                        {
                            facts.Add(new RefusedFact("give_currency could not resolve the targeted member."));
                            break;
                        }

                        Character? recipient = explicitRecipient ?? (operation.TryGetProperty("to", out _) ? ResolveRecipient(operation).AffectedCharacter : null);
                        if (recipient is not null)
                        {
                            recipient.Balances[currencyDef.Id] = checked(recipient.Balances.GetValueOrDefault(currencyDef.Id) + amount);
                            facts.Add(new TextFact(explicitRecipient is not null
                                ? $"{recipient.Name} receives {amount} {currencyDef.Name}."
                                : $"Received {amount} {currencyDef.Name}."));
                        }
                        else
                        {
                            CurrencyLedger.CreditSplit(State.Party, currencyDef.Id, amount);
                            facts.Add(new TextFact($"Received {amount} {currencyDef.Name}."));
                        }
                    }

                    RefreshSheets();
                    break;
                }
                case "give_xp":
                {
                    decimal amount = Math.Max(0m, CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    bool each = operation.TryGetProperty("each", out JsonElement eachEl) && eachEl.ValueKind == JsonValueKind.True;
                    if (operation.TryGetProperty("member", out _))
                    {
                        (_, Character? explicitRecipient, _) = ResolveExplicitMember(operation);
                        if (explicitRecipient is null)
                        {
                            facts.Add(new RefusedFact("give_xp could not resolve the targeted member."));
                            break;
                        }

                        runner.Advancement.AwardFromSource(owner, $"{path}.amount", "experience", amount, each: true, [!explicitRecipient.Durable.Dead], dice, facts, to: [explicitRecipient]);
                    }
                    else if (State.Party.Count > 0)
                    {
                        runner.Advancement.AwardFromSource(owner, $"{path}.amount", "experience", amount, each, State.Party.Select(c => !c.Durable.Dead).ToList(), dice, facts);
                    }

                    break;
                }
                case "learn_spell":
                {
                    Definition spellDef = Rules.Reference(owner, $"{path}.spell");
                    bool bypass = operation.TryGetProperty("bypass_checks", out JsonElement bypassEl) && bypassEl.ValueKind == JsonValueKind.True;
                    Func<Character, bool>? eligible = bypass ? null : candidate => Domains.SpellAccess.LearnProblem(Rules, candidate, spellDef) is null;
                    Character? targetChar = operation.TryGetProperty("member", out _)
                        ? ResolveExplicitMember(operation, eligible).TargetedCharacter
                        : ResolveRecipient(operation).AffectedCharacter;
                    if (targetChar is null)
                    {
                        facts.Add(new RefusedFact($"learn_spell could not resolve a target character for {spellDef.Name}."));
                        break;
                    }

                    string? problem = Domains.SpellAccess.LearnProblem(Rules, targetChar, spellDef);
                    if (!bypass && problem is not null)
                    {
                        facts.Add(new RefusedFact($"{targetChar.Name} cannot learn {spellDef.Name}: {problem}"));
                        break;
                    }

                    if (bypass && CharacterRules.SpellProblem(Rules, targetChar, spellDef) is not null)
                    {
                        targetChar.RetainedSpells = true;
                    }

                    if (!targetChar.Spells.Contains(spellDef))
                    {
                        targetChar.Spells.Add(spellDef);
                        facts.Add(new TextFact($"{targetChar.Name} learns {spellDef.Name}."));
                    }
                    else
                    {
                        facts.Add(new TextFact($"{targetChar.Name} already knows {spellDef.Name}."));
                    }

                    break;
                }
                case "take_currency":
                {
                    Definition currencyDef = Rules.Reference(owner, $"{path}.currency");
                    decimal amount = Math.Max(0m, CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    bool clamp = operation.TryGetProperty("clamp", out JsonElement clampEl) && clampEl.ValueKind == JsonValueKind.True;
                    bool convert = !operation.TryGetProperty("convert", out JsonElement convEl) || convEl.ValueKind != JsonValueKind.False;
                    bool silent = operation.TryGetProperty("silent", out JsonElement silentEl) && silentEl.ValueKind == JsonValueKind.True;
                    if (operation.TryGetProperty("place", out JsonElement kept))
                    {
                        PayAt(kept.GetString()!, currencyDef, -amount, facts);
                    }
                    else if (amount > 0m)
                    {
                        bool perCharacter = operation.TryGetProperty("member", out _) || operation.TryGetProperty("to", out _);
                        IReadOnlyDictionary<string, decimal> exchange = convert
                            ? Rules.CurrencyExchange
                            : new Dictionary<string, decimal>(StringComparer.Ordinal);
                        if (perCharacter)
                        {
                            (bool hasExplicitMember, Character? explicitRecipient, _) = ResolveExplicitMember(operation);
                            if (hasExplicitMember && explicitRecipient is null)
                            {
                                facts.Add(new RefusedFact("take_currency could not resolve the targeted member."));
                                break;
                            }

                            Character? recipient = explicitRecipient ?? ResolveRecipient(operation).AffectedCharacter;
                            if (recipient is null)
                            {
                                break;
                            }

                            IReadOnlyList<Character> singlePayer = [recipient];
                            decimal toTake = amount;
                            if (clamp)
                            {
                                decimal available = convert
                                    ? CurrencyLedger.EquivalentTotal(singlePayer, currencyDef.Id, exchange)
                                    : recipient.Balances.GetValueOrDefault(currencyDef.Id);
                                toTake = Math.Min(toTake, Math.Max(0m, available));
                            }

                            if (toTake > 0m)
                            {
                                if (!CurrencyLedger.CanPay(singlePayer, currencyDef.Id, toTake, exchange))
                                {
                                    facts.Add(new RefusedFact($"{recipient.Name} cannot pay {toTake} {currencyDef.Name}."));
                                    break;
                                }

                                CurrencyLedger.Pay(singlePayer, currencyDef.Id, toTake, exchange);
                                if (!silent)
                                {
                                    facts.Add(new TextFact($"{recipient.Name} pays {toTake} {currencyDef.Name}."));
                                }
                            }
                        }
                        else
                        {
                            decimal toTake = amount;
                            if (clamp)
                            {
                                decimal available = convert
                                    ? CurrencyLedger.EquivalentTotal(State.Party, currencyDef.Id, exchange)
                                    : State.Party.Sum(c => c.Balances.GetValueOrDefault(currencyDef.Id));
                                toTake = Math.Min(toTake, Math.Max(0m, available));
                            }

                            if (toTake > 0m)
                            {
                                if (!CurrencyLedger.CanPay(State.Party, currencyDef.Id, toTake, exchange))
                                {
                                    facts.Add(new RefusedFact($"The party cannot pay {toTake} {currencyDef.Name}."));
                                    break;
                                }

                                CurrencyLedger.Pay(State.Party, currencyDef.Id, toTake, exchange);
                                if (!silent)
                                {
                                    facts.Add(new TextFact($"Paid {toTake} {currencyDef.Name}."));
                                }
                            }
                        }
                    }

                    RefreshSheets();
                    break;
                }
                case "set_picture":
                {
                    bool hasPicture = operation.TryGetProperty("picture", out _);
                    bool clear = operation.TryGetProperty("clear", out JsonElement clearEl) && clearEl.ValueKind == JsonValueKind.True;
                    if (clear && !hasPicture)
                    {
                        State.Picture = null;
                        facts.Add(new MediaFact(null, null, null, ClearPicture: true));
                    }
                    else if (hasPicture && !clear && Rules.TryReference(owner, $"{path}.picture") is Definition pic)
                    {
                        State.Picture = pic;
                        facts.Add(new MediaFact(pic, null, null));
                    }
                    else
                    {
                        facts.Add(new RefusedFact("set_picture needs either \"picture\" (asset ID) or \"clear\": true, not both."));
                    }

                    break;
                }
                case "set_area_presentation":
                {
                    Definition targetArea = operation.TryGetProperty("area", out _)
                        ? Rules.Reference(owner, $"{path}.area")
                        : State.Area;
                    string? problem = Domains.PresentationCues.ApplyAreaPresentationOverride(Rules, State, targetArea, operation, owner, path);
                    if (problem is not null)
                    {
                        facts.Add(new RefusedFact(problem));
                    }

                    break;
                }
                case "strike":
                {
                    (Domains.StrikeFact? strike, string? problem) = Domains.SurfaceSounds.StrikeOf(Rules, State.Area, operation);
                    facts.Add(strike is null ? new RefusedFact(problem!) : strike);
                    break;
                }
                case "set_variable":
                {
                    Definition variableDef = Rules.Reference(owner, $"{path}.variable");
                    Kernel.Expressions.Value nextVal = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.value"), CurrentScope()));
                    runner.SetVariable(variableDef, nextVal, facts);
                    break;
                }
                case "map_set":
                case "map_add":
                case "map_remove":
                case "bit_set":
                case "bit_toggle":
                {
                    if (Domains.VariablesDomain.ApplyKeyed(op, Shared(operation, path)) is string keyedRefusal)
                    {
                        facts.Add(new RefusedFact(keyedRefusal));
                    }

                    break;
                }
                case "set_transport":
                {
                    Definition? transportDef = Rules.References.GetValueOrDefault((owner, $"{path}.transport"));
                    if (runner.Grid.SetTransport(transportDef, null, dice, facts, out Definition? hookEvent) && hookEvent is not null)
                    {
                        runner.Chain.Run(hookEvent, dice, facts);
                    }

                    break;
                }
                case "set_speaker_attitude":
                {
                    string? speaker = operation.TryGetProperty("speaker", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.String ? spEl.GetString() : null;
                    int? delta = operation.TryGetProperty("delta", out JsonElement dEl) && dEl.TryGetInt32(out int dv) ? dv : null;
                    int? value = operation.TryGetProperty("value", out JsonElement vEl) && vEl.TryGetInt32(out int vv) ? vv : null;
                    runner.Asking.AdjustSpeakerAttitude(speaker, delta, value);
                    break;
                }
                case "unlock_topic":
                {
                    runner.Asking.UnlockTopic(operation.GetProperty("topic").GetString()!);
                    break;
                }
                case "set_tile":
                {
                    Definition targetArea = operation.TryGetProperty("area", out _)
                        ? Rules.Reference(owner, $"{path}.area")
                        : State.Area;
                    int? atX = null;
                    int? atY = null;
                    if (operation.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() >= 2)
                    {
                        atX = atEl[0].GetInt32();
                        atY = atEl[1].GetInt32();
                    }

                    string? direction = operation.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String
                        ? dirEl.GetString()
                        : null;
                    if (string.Equals(direction, "target", StringComparison.OrdinalIgnoreCase))
                    {
                        direction = worldTarget?.DoorDirection is Facing targetFacing
                            ? Facings.Name(targetFacing)
                            : "facing";
                    }

                    int distance = operation.TryGetProperty("distance", out JsonElement distEl) && distEl.TryGetInt32(out int dv)
                        ? Math.Max(0, dv)
                        : string.Equals(direction, "here", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                    string? tileToken = operation.TryGetProperty("tile", out JsonElement tileEl) && tileEl.ValueKind == JsonValueKind.String
                        ? tileEl.GetString()
                        : null;
                    if (string.Equals(tileToken, "target", StringComparison.OrdinalIgnoreCase))
                    {
                        tileToken = !string.IsNullOrWhiteSpace(worldTarget?.Key)
                            ? worldTarget.Key
                            : operation.TryGetProperty("default_tile", out JsonElement defTileEl) && defTileEl.ValueKind == JsonValueKind.String
                                ? defTileEl.GetString()
                                : null;
                    }

                    bool clear = operation.TryGetProperty("clear", out JsonElement clearEl) && clearEl.ValueKind == JsonValueKind.True;
                    runner.Puzzles.ApplyTileRewrite(targetArea, atX, atY, direction, distance, tileToken, clear);
                    break;
                }
                case "set_wall":
                {
                    Definition targetArea = operation.TryGetProperty("area", out _)
                        ? Rules.Reference(owner, $"{path}.area")
                        : State.Area;
                    int changed = runner.Puzzles.ApplySingleEdgeRewrite(targetArea, operation, owner, path, dice, facts);
                    if (changed > 0)
                    {
                        facts.Add(new Domains.WallsChangedFact(targetArea.QualifiedId, changed, 0));
                    }

                    break;
                }
                case "move_party":
                {
                    string dirToken = operation.TryGetProperty("direction", out JsonElement mpDirEl) && mpDirEl.ValueKind == JsonValueKind.String
                        ? mpDirEl.GetString()!
                        : "facing";
                    Facing moveFacing = dirToken.ToLowerInvariant() switch
                    {
                        "north" => Facing.North,
                        "east" => Facing.East,
                        "south" => Facing.South,
                        "west" => Facing.West,
                        "back" => Facings.Turn(State.Facing, 2),
                        "left" => Facings.Turn(State.Facing, -1),
                        "right" => Facings.Turn(State.Facing, 1),
                        "target" => worldTarget?.DoorDirection ?? State.Facing,
                        _ => State.Facing,
                    };
                    int distance = operation.TryGetProperty("distance", out _)
                        ? Math.Max(0, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.distance", () => evaluator.Evaluate(
                            Rules.Expression(owner, $"{path}.distance"), CurrentScope()).Number)))
                        : 1;
                    bool requirePassable = !operation.TryGetProperty("require_passable", out JsonElement rpEl) || rpEl.GetBoolean();
                    bool stepBack = !operation.TryGetProperty("step_back", out JsonElement sbEl) || sbEl.GetBoolean();
                    string? failedText = operation.TryGetProperty("failed_text", out JsonElement ftEl) && ftEl.ValueKind == JsonValueKind.String
                        ? ftEl.GetString()
                        : null;

                    (int dx, int dy) = Facings.Step(moveFacing);
                    AreaMap map = runner.Grid.Map(State.Area);
                    bool wraps = State.Area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
                    Rules.AreaTilemaps.TryGetValue(State.Area, out ResolvedTilemap? tilemap);
                    int minDist = stepBack ? 1 : distance;
                    (int X, int Y)? chosen = null;
                    for (int step = distance; step >= minDist && step >= 0; step--)
                    {
                        int tx = State.X + (dx * step);
                        int ty = State.Y + (dy * step);
                        if (wraps)
                        {
                            tx = ((tx % map.Width) + map.Width) % map.Width;
                            ty = ((ty % map.Height) + map.Height) % map.Height;
                        }
                        else if (!map.Contains(tx, ty))
                        {
                            continue;
                        }

                        bool passable = true;
                        if (requirePassable)
                        {
                            if (tilemap is not null)
                            {
                                passable = runner.Grid.IsTilemapCellPassableForFoot(State.Area, tilemap, tx, ty, out _);
                            }
                            else
                            {
                                // On edge-wall grids, a cell is reachable if at least one of its edges isn't a solid wall.
                                passable = Enum.GetValues<Facing>().Any(f => map.EdgeOf(tx, ty, f) != Edge.Wall);
                            }
                        }

                        if (passable)
                        {
                            chosen = (tx, ty);
                            break;
                        }
                    }

                    if (chosen is not (int destX, int destY))
                    {
                        facts.Add(failedText is not null ? new TextFact(failedText) : new RefusedFact("The path is blocked; the spell fails to find a destination."));
                        break;
                    }

                    State.X = destX;
                    State.Y = destY;
                    State.Facing = moveFacing;
                    facts.Add(new ArrivedFact(State.Area.Name, State.X, State.Y, State.Facing));
                    runner.SyncTactics(dice, facts);
                    break;
                }
                case "teleport_party":
                {
                    string? failedText = operation.TryGetProperty("failed_text", out JsonElement ftEl) && ftEl.ValueKind == JsonValueKind.String
                        ? ftEl.GetString()
                        : null;
                    if (operation.TryGetProperty("destination", out JsonElement destEl) && destEl.ValueKind == JsonValueKind.String)
                    {
                        string destKind = destEl.GetString()!;
                        if (destKind == "start")
                        {
                            Definition startArea = Rules.Reference(State.Campaign, "$.start.area");
                            string startEntry = State.Campaign.Json.GetProperty("start").GetProperty("entry").GetString()!;
                            runner.MovePartyToArea(startArea, startEntry, dice, facts);
                            break;
                        }

                        string linkProp = destKind switch
                        {
                            "parent" => "parent",
                            "up" => "level_up",
                            "down" => "level_down",
                            _ => string.Empty,
                        };
                        if (linkProp.Length == 0 || !State.Area.Json.TryGetProperty(linkProp, out JsonElement linkEl))
                        {
                            facts.Add(failedText is not null ? new TextFact(failedText) : new RefusedFact($"There is no {destKind} destination from {State.Area.Name}."));
                            break;
                        }

                        Definition linkedArea = Rules.Reference(State.Area, $"$.{linkProp}.area");
                        string linkedEntry = linkEl.GetProperty("entry").GetString()!;
                        runner.MovePartyToArea(linkedArea, linkedEntry, dice, facts);
                        break;
                    }

                    Facing? facing = operation.TryGetProperty("facing", out JsonElement facingEl)
                        && facingEl.ValueKind == JsonValueKind.String
                        && Facings.TryParse(facingEl.GetString()!, out Facing parsedFacing)
                            ? parsedFacing
                            : null;
                    Definition targetArea = State.Area;
                    string? areaToken = operation.TryGetProperty("area_expr", out _)
                        ? CampaignRunner.Located(owner, $"{path}.area_expr", () => evaluator.Evaluate(
                            Rules.Expression(owner, $"{path}.area_expr"), CurrentScope()).Text)
                        : operation.TryGetProperty("area", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String
                            ? aEl.GetString()
                            : null;
                    if (!string.IsNullOrWhiteSpace(areaToken))
                    {
                        Definition? resolved = Rules.Find(DefinitionTypes.Area, areaToken, out _);
                        resolved ??= Rules.Find(DefinitionTypes.Area, $"{State.Campaign.Module}:{areaToken}", out _);
                        resolved ??= Rules.Find(DefinitionTypes.Area, $"{owner.Module}:{areaToken}", out _);
                        if (resolved is null)
                        {
                            facts.Add(failedText is not null ? new TextFact(failedText) : new RefusedFact($"Unknown destination area '{areaToken}'."));
                            break;
                        }

                        targetArea = resolved;
                    }

                    string? entryName = operation.TryGetProperty("entry_expr", out _)
                        ? CampaignRunner.Located(owner, $"{path}.entry_expr", () => evaluator.Evaluate(
                            Rules.Expression(owner, $"{path}.entry_expr"), CurrentScope()).Text)
                        : operation.TryGetProperty("entry", out JsonElement eEl) && eEl.ValueKind == JsonValueKind.String
                            ? eEl.GetString()
                            : null;
                    if (string.Equals(entryName, "target", StringComparison.OrdinalIgnoreCase))
                    {
                        entryName = worldTarget?.Key;
                    }

                    if (!string.IsNullOrWhiteSpace(entryName))
                    {
                        if (!targetArea.Json.TryGetProperty("entries", out JsonElement entriesEl) || !entriesEl.TryGetProperty(entryName, out _))
                        {
                            facts.Add(failedText is not null ? new TextFact(failedText) : new RefusedFact($"Area '{targetArea.Name}' has no entry '{entryName}'."));
                            break;
                        }

                        runner.MovePartyToArea(targetArea, entryName, dice, facts, facing);
                        break;
                    }

                    if (operation.TryGetProperty("at", out JsonElement tpAtEl) && tpAtEl.ValueKind == JsonValueKind.Array && tpAtEl.GetArrayLength() >= 2)
                    {
                        runner.MovePartyToCell(targetArea, tpAtEl[0].GetInt32(), tpAtEl[1].GetInt32(), facing ?? State.Facing, dice, facts);
                        break;
                    }

                    facts.Add(failedText is not null ? new TextFact(failedText) : new RefusedFact("Teleport destination is missing an entry, destination link, or coordinates."));
                    break;
                }
                case "set_lighting":
                {
                    bool clear = operation.TryGetProperty("clear", out JsonElement clearEl) && clearEl.GetBoolean();
                    if (clear)
                    {
                        if (State.Features.LightingOverride is Domains.GlobalLightingOverride prev)
                        {
                            State.Features.LightingOverride = null;
                            string label = string.IsNullOrWhiteSpace(prev.Name) ? "Magical lighting" : prev.Name;
                            facts.Add(new TextFact($"{label} fades and normal light returns."));
                        }

                        break;
                    }

                    string? name = operation.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString()
                        : null;
                    float? ambient = operation.TryGetProperty("ambient", out _)
                        ? Math.Clamp((float)CampaignRunner.Located(owner, $"{path}.ambient", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.ambient"), CurrentScope()).Number), 0f, 1f)
                        : null;
                    string? tint = operation.TryGetProperty("tint", out JsonElement tintEl) && tintEl.ValueKind == JsonValueKind.String
                        ? tintEl.GetString()
                        : null;
                    bool darkness = operation.TryGetProperty("darkness", out JsonElement darkEl) && darkEl.GetBoolean();
                    int? lightRadius = operation.TryGetProperty("light_radius", out _)
                        ? Math.Max(0, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.light_radius", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.light_radius"), CurrentScope()).Number)))
                        : null;
                    float? sun = operation.TryGetProperty("sun", out _)
                        ? Math.Max(0f, (float)CampaignRunner.Located(owner, $"{path}.sun", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.sun"), CurrentScope()).Number))
                        : null;
                    long? expiresStep = null;
                    if (operation.TryGetProperty("duration_steps", out _))
                    {
                        long steps = (long)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.duration_steps", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.duration_steps"), CurrentScope()).Number));
                        if (steps > 0)
                        {
                            expiresStep = checked(State.ElapsedSteps + steps);
                        }
                    }
                    else if (durationSteps is long spellSteps && spellSteps > 0)
                    {
                        expiresStep = checked(State.ElapsedSteps + spellSteps);
                    }

                    long? expiresMs = null;
                    if (operation.TryGetProperty("duration_ms", out _))
                    {
                        long ms = (long)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.duration_ms", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.duration_ms"), CurrentScope()).Number));
                        if (ms > 0)
                        {
                            expiresMs = checked(State.Clock.PresentMs + ms);
                        }
                    }

                    State.Features.LightingOverride = new Domains.GlobalLightingOverride(name, ambient, tint, darkness, lightRadius, sun, expiresStep, expiresMs);
                    string effectLabel = string.IsNullOrWhiteSpace(name) ? "Lighting override" : name;
                    facts.Add(new TextFact($"{effectLabel} takes effect."));
                    break;
                }
                case "set_modifier":
                {
                    if (Domains.ModifiersDomain.Set(runner.Context(dice, facts), operation) is string modifierRefusal)
                    {
                        facts.Add(new RefusedFact(modifierRefusal));
                    }

                    RefreshSheets();
                    break;
                }
                case "clear_modifier":
                {
                    Domains.ModifiersDomain.Clear(runner.Context(dice, facts), operation);
                    RefreshSheets();
                    break;
                }
                case "set_character_tag":
                {
                    Character? taggedChar;
                    Creature? taggedCreature = null;
                    if (operation.TryGetProperty("character", out JsonElement named))
                    {
                        taggedChar = runner.State.Characters.AllCharacters.Find(named.GetString()!);
                        if (taggedChar is null)
                        {
                            facts.Add(new RefusedFact($"no character has the ID '{named.GetString()}'."));
                            break;
                        }
                    }
                    else
                    {
                        (taggedChar, _, taggedCreature) = ResolveRecipient(operation);
                    }

                    string? addTag = operation.TryGetProperty("add_tag", out JsonElement addTagEl) && addTagEl.ValueKind == JsonValueKind.String
                        ? addTagEl.GetString()?.Trim()
                        : null;
                    string? removeTag = operation.TryGetProperty("remove_tag", out JsonElement remTagEl) && remTagEl.ValueKind == JsonValueKind.String
                        ? remTagEl.GetString()?.Trim()
                        : null;
                    if (!string.IsNullOrEmpty(addTag))
                    {
                        taggedChar?.Tags.Add(addTag);
                        taggedCreature?.Tags.Add(addTag);
                    }

                    if (!string.IsNullOrEmpty(removeTag))
                    {
                        taggedChar?.Tags.Remove(removeTag);
                        taggedCreature?.Tags.Remove(removeTag);
                    }

                    break;
                }
                case "spawn_object":
                case "destroy_object":
                case "slide_object":
                case "attach_object":
                case "detach_object":
                case "move_character":
                case "push_party":
                case "set_behavior":
                case "set_service":
                case "move_object":
                case "swap_objects":
                case "set_object_state":
                {
                    if (Domains.BoardOperations.Apply(op, Shared(operation, path) with { SpellTarget = worldTarget }) is string refusal)
                    {
                        facts.Add(new RefusedFact(refusal));
                    }

                    break;
                }
                case "set_lock":
                case "detect_trap":
                case "set_trap":
                case "disarm_trap":
                case "set_object_visibility":
                case "transfer_item":
                case "copy_item":
                case "enchant_item":
                case "grant_vision":
                case "reveal_area":
                {
                    Domains.WorldSpellOperations.ApplyWorldOperation(
                        runner,
                        owner,
                        operation,
                        path,
                        worldTarget,
                        selfCharacter,
                        selfMember,
                        self,
                        evaluator,
                        CurrentScope(),
                        dice,
                        facts);
                    break;
                }
                case "set_item_state":
                {
                    (Character? affectedCharacter, _, Creature affectedCreature) = ResolveRecipient(operation);
                    bool explicitTarget = HasExplicitItemTarget(operation);
                    HeldItem? targetHeld = TryResolveTargetedItem(runner, owner, operation, path, affectedCharacter ?? selfCharacter, affectedCreature);
                    if (targetHeld is null && !explicitTarget)
                    {
                        targetHeld = item;
                    }

                    if (targetHeld?.Copy is not ItemCopy held)
                    {
                        if (operation.TryGetProperty("place", out JsonElement missedPlaceEl)
                            && missedPlaceEl.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(missedPlaceEl.GetString()))
                        {
                            facts.Add(new RefusedFact($"No item copy was found at place '{missedPlaceEl.GetString()}'."));
                        }

                        break;
                    }

                    string key = operation.GetProperty("state").GetString()!;
                    Scope itemScope = CurrentScope() with { Item = held };
                    Kernel.Expressions.Value value = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.value"), itemScope));
                    if (held.Carries(key) && held.State[key] != value)
                    {
                        ItemCopy updated = held.With(key, value);
                        targetHeld.Set(updated);
                        facts.Add(new ItemStateFact((affectedCharacter ?? selfCharacter)?.Name ?? affectedCreature.Label, updated.DisplayName, key, value)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "alter_stat":
                {
                    (bool hasExplicitAlterMember, Character? explicitChar, int explicitMember) = ResolveExplicitMember(operation);
                    if (hasExplicitAlterMember && explicitChar is null)
                    {
                        facts.Add(new RefusedFact("alter_stat could not resolve the targeted member."));
                        break;
                    }

                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = explicitChar is not null
                        ? (explicitChar, explicitMember, explicitChar.ToLiveCreature())
                        : ResolveRecipient(operation);
                    string stat = operation.GetProperty("stat").GetString()!;
                    decimal delta = CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number);
                    if (delta != 0 && affectedCharacter is not null
                        && runner.Fights.AlterStat(affectedCharacter, stat, null, delta, out decimal changed, out decimal after))
                    {
                        RefreshSheets();
                        bool silentStat = operation.TryGetProperty("silent", out JsonElement silentStatEl) && silentStatEl.ValueKind == JsonValueKind.True;
                        facts.Add(new SceneStatAlteredFact(affectedMember, affectedCharacter.Name, stat, changed, after, Silent: silentStat)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "set_stat":
                {
                    (bool hasExplicitSetMember, Character? explicitChar, int explicitMember) = ResolveExplicitMember(operation);
                    if (hasExplicitSetMember && explicitChar is null)
                    {
                        facts.Add(new RefusedFact("set_stat could not resolve the targeted member."));
                        break;
                    }

                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = explicitChar is not null
                        ? (explicitChar, explicitMember, explicitChar.ToLiveCreature())
                        : ResolveRecipient(operation);
                    string stat = operation.GetProperty("stat").GetString()!;
                    decimal targetValue = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.value"), CurrentScope()).Number);
                    if (affectedCharacter is not null
                        && runner.Fights.AlterStat(affectedCharacter, stat, targetValue, 0, out decimal delta, out decimal after))
                    {
                        RefreshSheets();
                        if (delta != 0)
                        {
                            bool silentStat = operation.TryGetProperty("silent", out JsonElement silentStatEl) && silentStatEl.ValueKind == JsonValueKind.True;
                            facts.Add(new SceneStatAlteredFact(affectedMember, affectedCharacter.Name, stat, delta, after, Silent: silentStat)
                            {
                                Rolls = dice.Rolls.Skip(before).ToList(),
                            });
                        }
                    }

                    break;
                }
                case "summon":
                {
                    Summon(owner, path, operation, selfCharacter, Shared(operation, path), dice, facts);
                    break;
                }
                case "alter_level":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    decimal raw = CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number);
                    int delta = (int)decimal.Truncate(raw);
                    if (affectedCharacter is null)
                    {
                        break;
                    }

                    int applied = runner.Fights.AlterLevel(affectedCharacter, delta, dice, facts, out int newLevel);
                    if (applied != 0)
                    {
                        RefreshSheets();
                        facts.Add(new SceneLevelAlteredFact(affectedMember, affectedCharacter.Name, applied, newLevel)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "if":
                {
                    (bool hasIfMember, Character? ifChar, int ifMember) = ResolveExplicitMember(operation);
                    Creature ifSelf = hasIfMember && ifChar is not null ? ifChar.ToLiveCreature(ifChar.Name) : self;
                    Character? ifSelfChar = hasIfMember && ifChar is not null ? ifChar : selfCharacter;
                    int ifSelfMember = hasIfMember && ifChar is not null ? ifMember : selfMember;
                    Character? ifTargetChar = hasIfMember && ifChar is not null ? ifChar : character;
                    int ifTargetMember = hasIfMember && ifChar is not null ? ifMember : member;
                    Creature ifTargetCreature = hasIfMember && ifChar is not null ? ifSelf : creature;
                    Scope ifScope = hasIfMember && ifChar is not null ? CurrentScope() with { Self = ifSelf } : CurrentScope();

                    bool holds = CampaignRunner.Located(owner, $"{path}.when", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.when"), ifScope).Boolean);
                    string branch = holds ? "then" : "else";
                    if (operation.TryGetProperty(branch, out JsonElement branchOps))
                    {
                        damagedNonCombat |= ApplySceneOperationList(
                            owner,
                            $"{path}.{branch}",
                            branchOps,
                            ifTargetChar,
                            ifTargetMember,
                            ifTargetCreature,
                            ifSelfChar,
                            ifSelfMember,
                            ifSelf,
                            hasIfMember && ifChar is not null ? null : target,
                            evaluator,
                            dice,
                            facts,
                            durationDays,
                            durationSteps,
                            check,
                            outer,
                            quietBasic: false,
                            item: item,
                            worldTarget: worldTarget,
                            useParameters: useParameters,
                            spellPower: spellPower,
                            spellMaxPower: spellMaxPower,
                            spell: spell);
                    }

                    break;
                }
                case "check":
                {
                    Definition checkDef = Rules.Reference(owner, $"{path}.check");
                    (bool hasChkMember, Character? chkChar, int chkMember) = ResolveExplicitMember(operation);
                    bool bySelf = target is null
                        || (operation.TryGetProperty("by", out JsonElement byEl) && byEl.GetString() == "self");
                    (Character? rollerCharacter, int rollerMember, Creature roller) = hasChkMember && chkChar is not null
                        ? (chkChar, chkMember, chkChar.ToLiveCreature(chkChar.Name))
                        : bySelf
                            ? (selfCharacter, selfMember, self)
                            : (character, member, target!);
                    Creature? checkTarget = hasChkMember && chkChar is not null ? null : (bySelf ? target : self);
                    Scope chkScope = hasChkMember && chkChar is not null ? CurrentScope() with { Self = roller } : CurrentScope();
                    decimal bonus = operation.TryGetProperty("bonus", out _)
                        ? CampaignRunner.Located(owner, $"{path}.bonus", () => evaluator.Evaluate(
                            Rules.Expression(owner, $"{path}.bonus"), chkScope).Number)
                        : 0;
                    CheckResult result = CampaignRunner.Located(owner, $"{path}.check", () => evaluator.Check(checkDef, roller, checkTarget, bonus));
                    facts.Add(new SceneCheckFact(rollerMember, rollerCharacter?.Name ?? roller.Label, checkDef.Name, result)
                    {
                        Rolls = dice.Rolls.Skip(before).ToList(),
                    });
                    if (operation.TryGetProperty("outcomes", out JsonElement outcomes))
                    {
                        string? chosenTier = outcomes.TryGetProperty(result.Tier, out JsonElement tierOps)
                            ? result.Tier
                            : outcomes.TryGetProperty(result.Success ? "success" : "failure", out tierOps)
                                ? (result.Success ? "success" : "failure")
                                : null;
                        if (chosenTier is not null)
                        {
                            damagedNonCombat |= ApplySceneOperationList(
                                owner,
                                $"{path}.outcomes.{chosenTier}",
                                tierOps,
                                hasChkMember && chkChar is not null ? chkChar : character,
                                hasChkMember && chkChar is not null ? chkMember : member,
                                hasChkMember && chkChar is not null ? roller : creature,
                                hasChkMember && chkChar is not null ? chkChar : selfCharacter,
                                hasChkMember && chkChar is not null ? chkMember : selfMember,
                                hasChkMember && chkChar is not null ? roller : self,
                                hasChkMember && chkChar is not null ? null : target,
                                evaluator,
                                dice,
                                facts,
                                durationDays,
                                durationSteps,
                                check: result,
                                outer: check,
                                quietBasic: false,
                                item: item,
                                worldTarget: worldTarget,
                                useParameters: useParameters,
                                spellPower: spellPower,
                                spellMaxPower: spellMaxPower,
                                spell: spell);
                        }
                    }

                    break;
                }
                default:
                    throw new InvalidOperationException($"Operation \"{op}\" has no effect outside a turn-based fight; loading {owner.QualifiedId} should have refused it at {path}.");
            }

            bool opSilent = operation.TryGetProperty("silent", out JsonElement opSilentEl) && opSilentEl.ValueKind == JsonValueKind.True;
            NoteDeath(selfCharacter, selfMember, self, evaluator, facts, opSilent);
            if (!ReferenceEquals(creature, self))
            {
                NoteDeath(character, member, creature, evaluator, facts, opSilent);
            }
        }

        return damagedNonCombat;
    }

    private void Summon(Definition owner, string path, JsonElement operation, Character? by, Domains.SharedOperation shared, DiceRoller dice, List<PlayFact> facts)
    {
        Definition template = Rules.Reference(owner, $"{path}.character");
        if (by is null)
        {
            facts.Add(new RefusedFact($"nobody is there to summon {template.Name}."));
            return;
        }

        decimal chance = shared.Number("chance", 1);
        decimal count = chance <= 0 || (chance < 1 && !dice.Chance(chance)) ? 0 : shared.Number("count", 1);
        CheckSummon(owner, path, count, operation.TryGetProperty("lasts_ms", out _) ? shared.Number("lasts_ms") : null, out long? lastsMs);
        List<Character> made = runner.Temporaries.Summon(by, template, (int)count, lastsMs, operation.TryGetProperty("items", out JsonElement items) ? items.GetString() : null);
        facts.Add(new SceneSummonFact(by.Name, template.Name, made.Count, [.. made.Select(one => one.Name)]));
    }

    /// <summary>Checks how many a summon came to and how long they stay, for a fight and outside one alike.</summary>
    internal static void CheckSummon(Definition owner, string path, decimal count, decimal? lasts, out long? lastsMs)
    {
        if (count < 0m || count != decimal.Truncate(count) || count > int.MaxValue)
        {
            throw new RuleFailure(new ModuleDiagnostic("combat.summon", $"Summon count came to {count}; it must be a whole number >= 0.", owner.Module, owner.File, $"{path}.count"));
        }

        if (lasts is < 1 or > long.MaxValue / 2)
        {
            throw new RuleFailure(new ModuleDiagnostic("combat.summon", $"lasts_ms came to {lasts}; it must be at least 1.", owner.Module, owner.File, $"{path}.lasts_ms"));
        }

        lastsMs = lasts is decimal time ? (long)time : null;
    }

    /// <summary>Whether harm to <paramref name="character"/> happens where no fight watches for the party's defeat.</summary>
    private bool HurtsOutsideFight(Character? character) =>
        character is not null && State.PendingCombat is null && Domains.Tactics.TacticsArea.Find(Rules, State.Area.QualifiedId) is null;

    /// <summary>Gives money to someone or something at a place, or takes it when <paramref name="amount"/> is less than 0.</summary>
    private void PayAt(string place, Definition currency, decimal amount, List<PlayFact> facts)
    {
        if (GoodsAt(place, facts) is not Domains.Goods goods)
        {
            return;
        }

        if (goods.Balances.GetValueOrDefault(currency.Id) + amount < 0m)
        {
            facts.Add(new RefusedFact($"{goods.Name} doesn't have {-amount} {currency.Name}."));
            return;
        }

        goods.Pay(currency.Id, amount);
    }

    /// <summary>What is kept at the place an operation names, or null once it was refused.</summary>
    private Domains.Goods? GoodsAt(string place, List<PlayFact> facts)
    {
        string? at = Domains.Goods.PlaceOf(Rules, place, State.Campaign.Module, State.Area, State.Ask.ActiveCharacterId ?? "", out string? problem);
        if (at is null || Domains.Goods.At(runner, at) is not Domains.Goods goods)
        {
            facts.Add(new RefusedFact(problem ?? $"Nobody and nothing is at \"{place}\"."));
            return null;
        }

        return goods;
    }

    /// <summary>After an operation: whether it left someone dead by the ruleset's rule. A fighter's own fight says when it dies.</summary>
    private void NoteDeath(Character? character, int member, Creature creature, Evaluator evaluator, List<PlayFact> facts, bool silent = false)
    {
        if (character is not null
            && runner.Fights.FighterOf(character) is null
            && DefeatedRule.MarkDeath(Rules, creature, DefeatedRule.DefaultCombat(Rules), evaluator))
        {
            facts.Add(new SceneDeathFact(member, character.Name, Revived: false, Silent: silent || !runner.IsNoticeable(character)));
        }
    }

    internal static bool HasExplicitItemTarget(JsonElement operation) =>
        (operation.TryGetProperty("place", out JsonElement placeEl) && placeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(placeEl.GetString()))
        || operation.TryGetProperty("slot", out _)
        || operation.TryGetProperty("pack_index", out _)
        || operation.TryGetProperty("item", out _);

    /// <summary>
    /// Resolves an explicit item target on <c>set_item_state</c> / <c>enchant_item</c>
    /// via <c>place</c> (opaque <see cref="EntityPlace"/>), <c>slot</c> (equipped slot ID or item <c>kind</c>),
    /// <c>pack_index</c> (0-based pack index), or <c>item</c> (first equipped or carried copy of that item definition).
    /// </summary>
    internal static HeldItem? TryResolveTargetedItem(
        CampaignRunner runner,
        Definition owner,
        JsonElement operation,
        string path,
        Character? recipient,
        Creature? recipientCreature)
    {
        RuleSet rules = runner.Rules;
        Character? who = recipient ?? runner.State.Party.FirstOrDefault();

        if (operation.TryGetProperty("place", out JsonElement placeEl) && placeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(placeEl.GetString()))
        {
            Conditions.ResolvedItemPlace? resolved = Conditions.ItemPlaceResolver.TryResolve(runner, placeEl.GetString()!);
            if (resolved is null)
            {
                return null;
            }

            return new HeldItem(resolved.Read, resolved.Replace, resolved.Copy);
        }

        if (operation.TryGetProperty("slot", out JsonElement slotEl) && slotEl.ValueKind == JsonValueKind.String && who is not null)
        {
            string slotQuery = slotEl.GetString()!.Trim();
            int eqIndex = -1;
            if (rules.Find(DefinitionTypes.Slot, slotQuery, out _) is Definition slotDef)
            {
                eqIndex = EquipmentSlots.IndexAt(rules, who.Equipment, slotDef, 0);
            }

            if (eqIndex < 0)
            {
                for (int i = 0; i < who.Equipment.Count; i++)
                {
                    Definition eqItem = who.Equipment[i];
                    if (string.Equals(eqItem.Json.GetProperty("kind").GetString(), slotQuery, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(eqItem.Id, slotQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        eqIndex = i;
                        break;
                    }
                }
            }

            if (eqIndex >= 0 && eqIndex < who.Equipment.Count)
            {
                return MakeEquippedHeld(who, recipientCreature, eqIndex);
            }

            return null;
        }

        if (operation.TryGetProperty("pack_index", out JsonElement idxEl) && idxEl.ValueKind == JsonValueKind.Number)
        {
            int packIndex = idxEl.GetInt32();
            Pack pack = who is null ? runner.State.Inventory : runner.Packs.PackOf(runner.State, who);
            if (packIndex >= 0 && packIndex < pack.Count)
            {
                return MakePackHeld(pack, packIndex);
            }

            return null;
        }

        if (operation.TryGetProperty("item", out _))
        {
            Definition itemDef = rules.Reference(owner, $"{path}.item");
            if (who is not null)
            {
                for (int i = 0; i < who.Equipment.Count; i++)
                {
                    if (who.Equipment[i] == itemDef)
                    {
                        return MakeEquippedHeld(who, recipientCreature, i);
                    }
                }
            }

            Pack pack = who is null ? runner.State.Inventory : runner.Packs.PackOf(runner.State, who);
            for (int i = 0; i < pack.Count; i++)
            {
                if (pack[i] == itemDef)
                {
                    return MakePackHeld(pack, i);
                }
            }

            return null;
        }

        return null;
    }

    private static HeldItem MakeEquippedHeld(Character character, Creature? creature, int index)
    {
        ItemCopy initial = character.Equipment.CopyAt(index);
        return new HeldItem(
            () => index < character.Equipment.Count ? character.Equipment.CopyAt(index) : null,
            changed =>
            {
                character.Equipment.SetCopy(index, changed);
                if (creature is not null && index < creature.Equipment.Count)
                {
                    creature.Equipment.SetCopy(index, changed);
                }
            },
            initial);
    }

    private static HeldItem MakePackHeld(Pack pack, int index)
    {
        ItemCopy initial = pack.CopyAt(index)!;
        return new HeldItem(
            () => index < pack.CopyCells.Count ? pack.CopyAt(index) : null,
            changed => pack.Put(index, changed),
            initial);
    }

    private void IdentifyCharacterItems(Character character, string who, List<PlayFact> facts)
    {
        for (int index = 0; index < character.Equipment.Count; index++)
        {
            ItemCopy copy = character.Equipment.CopyAt(index);
            if (!copy.Identified)
            {
                ItemCopy revealed = copy.WithIdentified(true);
                character.Equipment.SetCopy(index, revealed);
                facts.Add(new ItemIdentifiedFact(who, copy.Item, copy.EffectiveUnknownName, revealed.DisplayName));
            }
        }

        IdentifyPack(character.Pack, who, facts);
        if (runner.Packs.SharesIn(State, character))
        {
            IdentifyPack(State.Inventory, who, facts);
        }
    }

    private static void IdentifyPack(Pack pack, string who, List<PlayFact> facts)
    {
        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy { Identified: false } copy)
            {
                ItemCopy revealed = copy.WithIdentified(true);
                pack.Put(cell, revealed);
                facts.Add(new ItemIdentifiedFact(who, copy.Item, copy.EffectiveUnknownName, revealed.DisplayName));
            }
        }
    }

    private void UncurseCharacterItems(Character character, string who, List<PlayFact> facts)
    {
        for (int index = 0; index < character.Equipment.Count; index++)
        {
            ItemCopy copy = character.Equipment.CopyAt(index);
            if (copy.Cursed)
            {
                character.Equipment.SetCopy(index, copy.WithCursed(false));
                facts.Add(new ItemUncursedFact(who, copy.Item, copy.DisplayName));
            }
        }

        UncursePack(character.Pack, who, facts);
        if (runner.Packs.SharesIn(State, character))
        {
            UncursePack(State.Inventory, who, facts);
        }
    }

    private static void UncursePack(Pack pack, string who, List<PlayFact> facts)
    {
        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack.CopyAt(cell) is ItemCopy { Cursed: true } copy)
            {
                pack.Put(cell, copy.WithCursed(false));
                facts.Add(new ItemUncursedFact(who, copy.Item, copy.DisplayName));
            }
        }
    }

    internal Scope Scope(Creature? creature = null, Creature? target = null, Definition? area = null)
    {
        Definition activeArea = area ?? State.Area;
        Domains.Tactics.TacticsState? tactics = Domains.Tactics.TacticsDomain.Find(State.Domains);
        return new Scope(
            creature,
            target,
            Variables: State.Variables,
            PartyItems: State.CarriedCopies,
            AreaVariables: State.ReadValuesFor(activeArea, Rules),
            AreaId: activeArea.Id,
            PartySize: State.Party.Count,
            PartyFacing: Facings.Name(State.Facing),
            CampaignSteps: State.ElapsedSteps,
            CampaignTurns: State.ElapsedTurns,
            CampaignDays: State.ElapsedDays,
            CampaignDate: runner.CurrentDate,
            CampaignTransport: State.Transport?.QualifiedId ?? "",
            SelectedMember: State.Party.Count > 0 ? Math.Clamp(State.SelectedMember ?? 1, 1, State.Party.Count) : 0,
            SelectedMemberId: State.Party.Count > 0 ? State.Party[Math.Clamp(State.SelectedMember ?? 1, 1, State.Party.Count) - 1].Id : "",
            PartyMembers: State.Party.Select(character => character.ToCreature()),
            AreaEdge: edgeId => runner.Grid.NamedEdgeState(activeArea, edgeId),
            ActionCharge: tactics?.ActiveActionCharge ?? 0m,
            ActionHeldMs: tactics?.ActiveActionHeldMs ?? 0,
            LocateCharacter: (id, areaFilter) => runner.Actors.LocateForExpression(id, areaFilter, activeArea),
            OwnerOf: target => runner.AreaObjects.OwnerOf(activeArea, target),
            CountWitnesses: (radius, los) => runner.Actors.WitnessesOf(null, activeArea, runner.Actors.PartyPlace(), radius, los).Count,
            CharacterInSight: id => runner.Actors.IsInSightOfParty(activeArea, id),
            Memory: runner.Actors.Memory,
            FaultCount: filter => Domains.ActorsDomain.StateOf(State.Domains).CountFaults(filter),
            SpeakerId: runner.Asking.ResolveSpeakerId(State.PendingAsk) ?? "",
            SpeakerFaction: State.Ask.ActiveSpeakerFaction ?? "",
            SpeakerParty: State.Ask.ActivePartyId ?? "",
            SpeakerAttitude: id => runner.Asking.SpeakerAttitude(id),
            TopicAsked: (topic, id) => runner.Asking.HasAskedTopic(topic, id),
            TopicKnown: topic => runner.Asking.IsTopicKnown(topic),
            TileAt: (x, y, areaFilter) => ResolveTileInfo(activeArea, x, y, areaFilter),
            TileAtDir: (dir, dist) => ResolveTileInfoDir(activeArea, dir, dist),
            ObjectAt: (x, y, areaFilter) => ResolveBoardObjectAt(activeArea, x, y, areaFilter),
            ObjectHasTag: (id, tag, areaFilter) => ResolveBoardObjectHasTag(activeArea, id, tag, areaFilter),
            CharacterHasTag: (id, tag) => State.Characters.AllCharacters.Find(id)?.Tags.Contains(tag) == true,
            ObjectStateValue: (id, key, areaFilter) => ResolveBoardObjectState(activeArea, id, key, areaFilter),
            AttachedCount: () => runner.Board.AttachedIdsIn(activeArea).Count,
            IsAttached: id => runner.Board.AttachedIdsIn(activeArea).Contains(id),
            BoardGroupCount: (filter, minSize, areaFilter) => runner.Board.GroupCount(ResolveBoardArea(activeArea, areaFilter), filter, minSize),
            BoardLargestGroup: (filter, areaFilter) => runner.Board.LargestGroup(ResolveBoardArea(activeArea, areaFilter), filter),
            BehaviorState: runner.Actors.BehaviorStateOf,
            BalanceAt: (place, currency) => Domains.Goods.At(runner, place)?.Balances.GetValueOrDefault(currency[(currency.IndexOf(':', StringComparison.Ordinal) + 1)..]) ?? 0m,
            ScriptState: ResolveScriptState,
            KeyedMapGet: (scope, map, key, defVal, selfId) => Domains.KeyedState.GetMapValue(Rules, State, scope, map, key, defVal, selfId, activeArea),
            KeyedMapHas: (scope, map, key, selfId) => Domains.KeyedState.HasMapKey(Rules, State, scope, map, key, selfId, activeArea),
            KeyedMapCount: (scope, map, selfId) => Domains.KeyedState.CountMapKeys(Rules, State, scope, map, selfId, activeArea),
            KeyedBitTest: (scope, bitset, index, selfId) => Domains.KeyedState.TestBit(Rules, State, scope, bitset, index, selfId, activeArea),
            KeyedBitCount: (scope, bitset, selfId) => Domains.KeyedState.CountBits(Rules, State, scope, bitset, selfId, activeArea),
            KeyedBitFirst: (scope, bitset, selfId) => Domains.KeyedState.FirstSetBit(Rules, State, scope, bitset, selfId, activeArea));
    }

    private Kernel.Expressions.Value? ResolveScriptState(string moduleId, string field)
    {
        Sdk.Scripts.ModuleScriptsLoaded? loaded = Rules.Scripts.Modules
            .FirstOrDefault(m => string.Equals(m.Id, moduleId, StringComparison.Ordinal));
        if (loaded is null)
        {
            return null;
        }

        Kernel.Modules.ScriptStateField? declared = loaded.Declared.State
            .FirstOrDefault(entry => string.Equals(entry.Name, field, StringComparison.Ordinal));
        if (declared is null)
        {
            return null;
        }

        JsonElement value = declared.Default;
        if (State.Domains.Find(Sdk.Scripts.ScriptsSection.Instance) is Sdk.Scripts.ScriptState scriptState
            && scriptState.Of(loaded.Id).Fields.TryGetValue(field, out JsonElement stored))
        {
            bool invalid = false;
            JsonElement? normalized = Kernel.Scripts.ScriptSchema.NormalizeJson(stored, declared.Type, field, (_, _) => invalid = true);
            if (!invalid && normalized is JsonElement ok)
            {
                value = ok;
            }
        }

        return Kernel.Scripts.ScriptSchema.TryToScalar(value);
    }

    private Definition ResolveBoardArea(Definition activeArea, string? areaFilter)
    {
        if (string.IsNullOrWhiteSpace(areaFilter))
        {
            return activeArea;
        }

        return Rules.Find(DefinitionTypes.Area, areaFilter, out _)
            ?? Rules.OfType(DefinitionTypes.Area).FirstOrDefault(a => string.Equals(a.Id, areaFilter, StringComparison.OrdinalIgnoreCase))
            ?? activeArea;
    }

    private (string Id, string Kind)? ResolveBoardObjectAt(Definition activeArea, int x, int y, string? areaFilter)
    {
        Definition area = ResolveBoardArea(activeArea, areaFilter);
        return runner.Board.At(area, x, y) is Domains.BoardObject obj ? (obj.Id, obj.Kind) : null;
    }

    private bool ResolveBoardObjectHasTag(Definition activeArea, string id, string tag, string? areaFilter)
    {
        Definition area = ResolveBoardArea(activeArea, areaFilter);
        return runner.Board.Find(area, id) is Domains.BoardObject obj
            && obj.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase);
    }

    private string ResolveBoardObjectState(Definition activeArea, string id, string key, string? areaFilter)
    {
        Definition area = ResolveBoardArea(activeArea, areaFilter);
        return runner.Board.Find(area, id) is Domains.BoardObject obj
            && obj.State.TryGetValue(key, out string? value)
                ? value
                : "";
    }

    private (char Glyph, string Name)? ResolveTileInfo(Definition defaultArea, int x, int y, string? areaFilter)
    {
        Definition? targetArea = string.IsNullOrWhiteSpace(areaFilter)
            ? defaultArea
            : Rules.Find(DefinitionTypes.Area, areaFilter, out _);
        if (targetArea is null || !Rules.AreaTilemaps.TryGetValue(targetArea, out ResolvedTilemap? tilemap))
        {
            return null;
        }

        bool wrap = targetArea.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
        if (wrap)
        {
            x = ((x % tilemap.Width) + tilemap.Width) % tilemap.Width;
            y = ((y % tilemap.Height) + tilemap.Height) % tilemap.Height;
        }
        else if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return null;
        }

        TileGlyph? glyph = runner.Lighting.TopTileGlyphAt(targetArea, tilemap, x, y);
        return glyph is null ? null : (glyph.Glyph, glyph.Name);
    }

    private (char Glyph, string Name)? ResolveTileInfoDir(Definition activeArea, string direction, int distance)
    {
        if (!Rules.AreaTilemaps.TryGetValue(activeArea, out ResolvedTilemap? tilemap))
        {
            return null;
        }

        (int x, int y) = runner.Puzzles.ResolveDirectionalCell(activeArea, tilemap, direction, distance);
        if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
        {
            return null;
        }

        TileGlyph? glyph = runner.Lighting.TopTileGlyphAt(activeArea, tilemap, x, y);
        return glyph is null ? null : (glyph.Glyph, glyph.Name);
    }

    private static void FilterPackInPlace(Pack pack, Func<ItemCopy, bool> keep)
    {
        for (int i = pack.CopyCells.Count - 1; i >= 0; i--)
        {
            if (i >= pack.CopyCells.Count)
            {
                continue;
            }

            if (pack.CopyCells[i] is ItemCopy copy && !keep(copy))
            {
                pack.RemoveAt(i);
            }
        }
    }

    private static HashSet<string>? ReadStringSet(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        HashSet<string> set = new(StringComparer.Ordinal);
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                set.Add(item.GetString()!);
            }
        }

        return set.Count > 0 ? set : null;
    }
}

/// <summary>
/// The item copy an item's own operations run for, read and replaced where
/// it lies. <see cref="Copy"/> is the copy still there to change (null once
/// it is consumed or decayed); <see cref="Seen"/> is what <c>item.*</c>
/// expressions read: that copy, or the copy as it was used.
/// </summary>
internal sealed class HeldItem(Func<ItemCopy?> read, Action<ItemCopy> replace, ItemCopy used)
{
    public ItemCopy? Copy => read();

    public ItemCopy Seen => read() ?? used;

    public void Set(ItemCopy copy) => replace(copy);
}
