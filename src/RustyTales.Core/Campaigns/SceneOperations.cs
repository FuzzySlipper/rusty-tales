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
        Creature creature = character.ToCreature();
        bool hasCaster = casterCharacter is not null;
        bool sameCharacter = hasCaster && ReferenceEquals(casterCharacter, character);
        Creature self = hasCaster
            ? (sameCharacter ? creature : casterCharacter!.ToCreature())
            : creature;
        Creature? target = hasCaster ? creature : null;
        Character selfCharacter = casterCharacter ?? character;
        int selfMember = casterMember ?? member;
        Evaluator evaluator = new(Rules, dice);
        bool damagedNonCombat = ApplySceneOperationList(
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
            spell: spell);
        Sync(character, creature);
        Domains.Systemic.SystemicDomain.SyncPartyMemberClockIndex(State, character);
        if (hasCaster && !sameCharacter)
        {
            Sync(casterCharacter!, self);
            Domains.Systemic.SystemicDomain.SyncPartyMemberClockIndex(State, casterCharacter!);
        }

        return damagedNonCombat && runner.PartyStatus.CheckNonCombatPartyDefeat(dice, facts);
    }

    /// <summary>
    /// Runs <paramref name="operations"/> on a creature that is no party member (a tactical
    /// body's monster member): its tracks and conditions are <paramref name="creature"/>'s
    /// durable state. Operations that need a character (identify, uncurse, alter_stat,
    /// alter_level) do nothing to it.
    /// </summary>
    internal void ApplyToCreature(Definition owner, string operationsPath, JsonElement operations, Creature creature, DiceRoller dice, List<PlayFact> facts)
    {
        Evaluator evaluator = new(Rules, dice);
        ApplySceneOperationList(owner, operationsPath, operations, null, 0, creature, null, 0, creature, null, evaluator, dice, facts, null, null, check: null, outer: null, quietBasic: false);
    }

    /// <summary>
    /// Executes a full ruleset <c>action</c> definition (check, outcomes, always, damage, damage_type,
    /// modifiers, armor absorption, and conditions) with <paramref name="attacker"/> as <c>self</c>,
    /// <paramref name="defender"/> as <c>target</c>, and optional <paramref name="weapon"/> as <c>item</c>/<c>use</c>.
    /// </summary>
    internal void ApplyCombatAction(
        Definition combatAction,
        Creature attacker,
        Character? attackerChar,
        int attackerMember,
        ItemCopy? weapon,
        Creature defender,
        Character? defenderChar,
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
            facts.Add(new SceneCheckFact(attackerMember, attackerChar?.Name ?? attacker.Label, checkDef.Name, checkResult)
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

        if (defenderChar is not null)
        {
            Sync(defenderChar, defender);
            Domains.Systemic.SystemicDomain.SyncPartyMemberClockIndex(State, defenderChar);
        }

        if (attackerChar is not null && !ReferenceEquals(attackerChar, defenderChar))
        {
            Sync(attackerChar, attacker);
            Domains.Systemic.SystemicDomain.SyncPartyMemberClockIndex(State, attackerChar);
        }

        if (damagedNonCombat)
        {
            runner.PartyStatus.CheckNonCombatPartyDefeat(dice, facts);
        }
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
        Scope CurrentScope() => Scope(self, target) with { Check = check, Outer = outer, Item = item?.Seen, Use = useParameters, SpellPower = spellPower, SpellMaxPower = spellMaxPower, Spell = spell };

        // The list's creatures were made from their characters before it ran; a keyed stat or check modifier
        // set or cleared on a character reaches them, so later operations in the same list see it.
        void SyncKeyedModifiers()
        {
            void Copy(Character? from, Creature? to)
            {
                if (from is not null && to is not null)
                {
                    to.KeyedModifiers.Clear();
                    to.KeyedModifiers.AddRange(from.KeyedModifiers);
                }
            }

            Copy(character, creature);
            Copy(selfCharacter, self);
            Copy(character, target);
        }

        (Character? AffectedCharacter, int AffectedMember, Creature AffectedCreature) ResolveRecipient(JsonElement operation)
        {
            bool targetsSelf = target is null
                || (operation.TryGetProperty("to", out JsonElement toEl) && toEl.GetString() == "self");
            return targetsSelf
                ? (selfCharacter, selfMember, self)
                : (character, member, creature);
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
                        : DefaultCombatTrack();
                    string? damageType = operation.TryGetProperty("damage_type", out JsonElement typeElement) ? typeElement.GetString() : null;
                    decimal rawAmount = CampaignRunner.Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    decimal amount = rawAmount;
                    if (damageType is not null && amount > 0)
                    {
                        amount = CampaignRunner.Located(owner, path, () => evaluator.AdjustDamage(affectedCreature, target is null ? null : self, damageType, amount));
                    }

                    TrackOperations.TrackDamageResult damageResult = CampaignRunner.Located(owner, path, () => TrackOperations.DamageWithAbsorption(Rules, evaluator, affectedCreature, track, amount, damageType));
                    foreach ((Definition shieldTrack, decimal absorbedAmount, decimal shieldRemaining) in damageResult.Absorbed)
                    {
                        facts.Add(new SceneDamageFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, shieldTrack, absorbedAmount, shieldRemaining, damageType));
                    }

                    facts.Add(new SceneDamageFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, damageResult.PrimaryApplied, damageResult.PrimaryRemaining, damageType)
                    {
                        Rolls = dice.Rolls.Skip(before).ToList(),
                    });

                    // Unify creature damage with systemic stimulus delivery when damage_type names a declared stimulus.
                    if (damageType is not null && rawAmount > 0 && affectedCharacter is not null && affectedMember >= 1
                        && Rules.Find(Domains.Systemic.SystemicDefinitions.Stimulus, damageType, out _) is Definition stimDef
                        && Domains.Systemic.SystemicDomain.Find(State.Domains) is Domains.Systemic.SystemicRuntimeState systemicRuntime)
                    {
                        affectedCreature.ActiveConditions.CopyInto(affectedCharacter.ActiveConditions);
                        long nowMs = Domains.Systemic.StimulusEngine.CurrentGameMs(runner);
                        Domains.Systemic.StimulusEngine.DeliverStimulus(
                            runner,
                            stimDef,
                            rawAmount,
                            Conditions.EntityPlace.PartyMember(affectedMember - 1),
                            null,
                            nowMs,
                            dice,
                            systemicRuntime.ClockIndex,
                            facts,
                            applyCreatureTrackDamage: false);
                        affectedCharacter.ActiveConditions.CopyInto(affectedCreature.ActiveConditions);
                    }

                    if (affectedCharacter is not null
                        && State.PendingCombat is null
                        && Domains.Tactics.TacticsArea.Find(Rules, State.Area.QualifiedId) is null)
                    {
                        Sync(affectedCharacter, affectedCreature);
                        damagedNonCombat = true;
                    }

                    break;
                }
                case "heal":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition track = operation.TryGetProperty("track", out _)
                        ? Rules.Reference(owner, $"{path}.track")
                        : DefaultCombatTrack();
                    decimal amount = CampaignRunner.Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    decimal applied = CampaignRunner.Located(owner, path, () => TrackOperations.Heal(evaluator, affectedCreature, track, amount));
                    if (!quietBasic)
                    {
                        facts.Add(new SceneHealFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, applied, affectedCreature.Track(track.Id).Current ?? 0)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "set_track":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition track = operation.TryGetProperty("track", out _)
                        ? Rules.Reference(owner, $"{path}.track")
                        : DefaultCombatTrack();
                    decimal targetValue = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.value"), CurrentScope()).Number);
                    decimal delta = CampaignRunner.Located(owner, path, () => TrackOperations.Set(evaluator, affectedCreature, track, targetValue));
                    decimal now = affectedCreature.Track(track.Id).Current ?? 0;
                    if (delta > 0 && !quietBasic)
                    {
                        facts.Add(new SceneHealFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, delta, now)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }
                    else if (delta < 0)
                    {
                        if (!quietBasic)
                        {
                            facts.Add(new SceneDamageFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, -delta, now, null)
                            {
                                Rolls = dice.Rolls.Skip(before).ToList(),
                            });
                        }

                        if (affectedCharacter is not null
                            && State.PendingCombat is null
                            && Domains.Tactics.TacticsArea.Find(Rules, State.Area.QualifiedId) is null)
                        {
                            Sync(affectedCharacter, affectedCreature);
                            damagedNonCombat = true;
                        }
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
                    long systemicNowMs = Math.Max(State.Time.GameMs, State.Clock.ElapsedMs);

                    Conditions.ConditionExpiry expiry = Conditions.ConditionExpiry.Permanent;
                    if (operation.TryGetProperty("duration_ms", out _))
                    {
                        // Systemic conditions share the unified game clock with their pulse schedule (#12015);
                        // ordinary creature timers stay on the simulation clock.
                        decimal ms = CampaignRunner.Located(owner, $"{path}.duration_ms", () => Math.Max(0, evaluator.Evaluate(Rules.Expression(owner, $"{path}.duration_ms"), CurrentScope()).Number));
                        long deltaMs = (long)Math.Ceiling(ms);
                        expiry = isSystemic
                            ? Conditions.ConditionExpiry.SystemicGameMs(checked(systemicNowMs + deltaMs))
                            : Conditions.ConditionExpiry.GameMs(checked(State.Clock.ElapsedMs + deltaMs));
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
                    affectedCreature.ActiveConditions.Apply(condition, expiry, nextEmitGameMs: nextEmit, replaceExpiry: true);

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
                    Domains.CalendarConfig calendar = runner.Calendar;
                    decimal minutes = operation.TryGetProperty("minutes", out _)
                        ? CampaignRunner.Located(owner, $"{path}.minutes", () => Math.Max(0m, evaluator.Evaluate(Rules.Expression(owner, $"{path}.minutes"), CurrentScope()).Number))
                        : 0m;
                    decimal hours = operation.TryGetProperty("hours", out _)
                        ? CampaignRunner.Located(owner, $"{path}.hours", () => Math.Max(0m, evaluator.Evaluate(Rules.Expression(owner, $"{path}.hours"), CurrentScope()).Number))
                        : 0m;
                    decimal days = operation.TryGetProperty("days", out _)
                        ? CampaignRunner.Located(owner, $"{path}.days", () => Math.Max(0m, evaluator.Evaluate(Rules.Expression(owner, $"{path}.days"), CurrentScope()).Number))
                        : 0m;
                    long deltaGameMs = checked(
                        (long)Math.Round(minutes * calendar.MsPerMinute, MidpointRounding.AwayFromZero)
                        + (long)Math.Round(hours * calendar.MsPerHour, MidpointRounding.AwayFromZero)
                        + calendar.DaysToGameMs(days));
                    string reason = operation.TryGetProperty("reason", out JsonElement rEl) && !string.IsNullOrWhiteSpace(rEl.GetString())
                        ? rEl.GetString()!
                        : "event";
                    if (deltaGameMs > 0)
                    {
                        // R12015-5: Commit any earlier operations in the same list before jumping the clock so
                        // scheduled systemic timers fire during the jump, then refresh local copies so outer Sync
                        // cannot overwrite the jump's transitions.
                        if (character is not null)
                        {
                            Sync(character, creature);
                            Domains.Systemic.SystemicDomain.SyncPartyMemberClockIndex(State, character);
                        }
                        else
                        {
                            Domains.Systemic.SystemicDomain.SyncDurableClockIndex(State, creature.Durable);
                        }

                        if (selfCharacter is not null && !ReferenceEquals(selfCharacter, character))
                        {
                            Sync(selfCharacter, self);
                            Domains.Systemic.SystemicDomain.SyncPartyMemberClockIndex(State, selfCharacter);
                        }

                        runner.JumpTime(deltaGameMs, reason, dice, facts, emitFact: true);

                        if (character is not null)
                        {
                            character.Durable.CopyInto(creature.Durable);
                        }

                        if (selfCharacter is not null && !ReferenceEquals(selfCharacter, character))
                        {
                            selfCharacter.Durable.CopyInto(self.Durable);
                        }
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
                    bool hasStateOverrides = operation.TryGetProperty("state", out JsonElement stateMap) && stateMap.ValueKind == JsonValueKind.Object;
                    Character? recipient = ResolveRecipient(operation).AffectedCharacter ?? State.Party.FirstOrDefault();
                    Pack targetPack = runner.Packs.Shared || recipient is null ? State.Inventory : recipient.Pack;
                    ItemCopy? lastCopy = null;
                    for (int n = 0; n < count; n++)
                    {
                        ItemCopy copy = ItemCopy.Default(itemDef);
                        if (!string.IsNullOrWhiteSpace(ownerStamp))
                        {
                            copy = copy.WithOwner(string.Equals(ownerStamp, "none", StringComparison.OrdinalIgnoreCase) ? null : ownerStamp);
                        }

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

                        targetPack.Add(copy);
                        lastCopy = copy;
                    }

                    if (count > 0)
                    {
                        facts.Add(new TextFact($"Received {count}x {lastCopy?.DisplayName ?? itemDef.Name}."));
                    }

                    break;
                }
                case "take_item":
                {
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

                        facts.Add(new TextFact($"Consumed 1x {takenName}."));
                        break;
                    }

                    Definition itemDef = Rules.Reference(owner, $"{path}.item");
                    int count = operation.TryGetProperty("count", out _)
                        ? Math.Max(0, (int)Math.Floor(CampaignRunner.Located(owner, $"{path}.count", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.count"), CurrentScope()).Number)))
                        : 1;
                    Character? recipient = ResolveRecipient(operation).AffectedCharacter;
                    int available = State.Inventory.Copies.Count(c => c.Item == itemDef)
                        + State.Party.Sum(m => m.Pack.Copies.Count(c => c.Item == itemDef));
                    if (available < count)
                    {
                        facts.Add(new RefusedFact($"The party lacks {count}x {itemDef.Name} (has {available})."));
                        break;
                    }

                    int remaining = count;
                    if (recipient is not null)
                    {
                        remaining = RemoveItemCopies(recipient.Pack, itemDef, remaining);
                    }

                    remaining = RemoveItemCopies(State.Inventory, itemDef, remaining);
                    foreach (Character ally in State.Party)
                    {
                        if (remaining <= 0)
                        {
                            break;
                        }

                        if (!ReferenceEquals(ally, recipient))
                        {
                            remaining = RemoveItemCopies(ally.Pack, itemDef, remaining);
                        }
                    }

                    if (count > 0)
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
                    if (!Domains.SpellAccess.TryInscribe(Rules, State, recipient, bookDef, spellDef, out ItemCopy? updatedBook, out bool alreadyPresent, out string? error))
                    {
                        facts.Add(new RefusedFact(error ?? $"Could not inscribe {spellDef.Name}."));
                        break;
                    }

                    facts.Add(new TextFact(alreadyPresent
                        ? $"{spellDef.Name} is already inscribed in {updatedBook!.DisplayName}."
                        : $"Inscribed {spellDef.Name} into {updatedBook!.DisplayName}."));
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
                        recipient.Equipment.Clear();
                        recipient.Equipment.AddCopies(keptEquip);
                    }

                    if (clearPack)
                    {
                        if (recipient is not null)
                        {
                            FilterPackInPlace(recipient.Pack, ShouldKeep);
                        }

                        if (runner.Packs.Shared)
                        {
                            FilterPackInPlace(State.Inventory, ShouldKeep);
                        }
                    }

                    break;
                }
                case "give_currency":
                {
                    Definition currencyDef = Rules.Reference(owner, $"{path}.currency");
                    decimal amount = Math.Max(0m, CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    if (amount > 0m && State.Party.Count > 0)
                    {
                        Character? recipient = operation.TryGetProperty("to", out _) ? ResolveRecipient(operation).AffectedCharacter : null;
                        if (recipient is not null)
                        {
                            recipient.Balances[currencyDef.Id] = checked(recipient.Balances.GetValueOrDefault(currencyDef.Id) + amount);
                        }
                        else
                        {
                            CurrencyLedger.CreditSplit(State.Party, currencyDef.Id, amount);
                        }

                        facts.Add(new TextFact($"Received {amount} {currencyDef.Name}."));
                    }

                    break;
                }
                case "take_currency":
                {
                    Definition currencyDef = Rules.Reference(owner, $"{path}.currency");
                    decimal amount = Math.Max(0m, CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    if (amount > 0m)
                    {
                        IReadOnlyDictionary<string, decimal> exchange = Rules.CurrencyExchange;
                        if (!CurrencyLedger.CanPay(State.Party, currencyDef.Id, amount, exchange))
                        {
                            facts.Add(new RefusedFact($"The party cannot pay {amount} {currencyDef.Name}."));
                            break;
                        }

                        CurrencyLedger.Pay(State.Party, currencyDef.Id, amount, exchange);
                        facts.Add(new TextFact($"Paid {amount} {currencyDef.Name}."));
                    }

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
                {
                    string? scopeText = operation.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString() : null;
                    string mapName = operation.GetProperty("map").GetString()!;
                    string key = Domains.KeyedState.NormalizeKey(CampaignRunner.Located(owner, $"{path}.key", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.key"), CurrentScope())));
                    decimal val = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.value"), CurrentScope()).Number);
                    Domains.KeyedState.SetMapValue(Rules, State, scopeText, mapName, key, val, self.CharacterId);
                    break;
                }
                case "map_add":
                {
                    string? scopeText = operation.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString() : null;
                    string mapName = operation.GetProperty("map").GetString()!;
                    string key = Domains.KeyedState.NormalizeKey(CampaignRunner.Located(owner, $"{path}.key", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.key"), CurrentScope())));
                    decimal amt = CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number);
                    Domains.KeyedState.AddMapValue(Rules, State, scopeText, mapName, key, amt, self.CharacterId);
                    break;
                }
                case "map_remove":
                {
                    string? scopeText = operation.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString() : null;
                    string mapName = operation.GetProperty("map").GetString()!;
                    string key = Domains.KeyedState.NormalizeKey(CampaignRunner.Located(owner, $"{path}.key", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.key"), CurrentScope())));
                    Domains.KeyedState.RemoveMapKey(Rules, State, scopeText, mapName, key, self.CharacterId);
                    break;
                }
                case "bit_set":
                {
                    string? scopeText = operation.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString() : null;
                    string bitsetName = operation.GetProperty("bitset").GetString()!;
                    int idx = (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.index", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.index"), CurrentScope()).Number));
                    bool val = !operation.TryGetProperty("value", out _) || CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.value"), CurrentScope()).Boolean);
                    if (idx >= 0)
                    {
                        Domains.KeyedState.SetBit(Rules, State, scopeText, bitsetName, idx, val, self.CharacterId);
                    }

                    break;
                }
                case "bit_toggle":
                {
                    string? scopeText = operation.TryGetProperty("scope", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString() : null;
                    string bitsetName = operation.GetProperty("bitset").GetString()!;
                    int idx = (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.index", () => evaluator.Evaluate(Rules.Expression(owner, $"{path}.index"), CurrentScope()).Number));
                    if (idx >= 0)
                    {
                        Domains.KeyedState.ToggleBit(Rules, State, scopeText, bitsetName, idx, self.CharacterId);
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
                case "move_roaming_party":
                {
                    string partyId = operation.GetProperty("party").GetString()!;
                    Definition targetArea = Rules.Reference(owner, $"{path}.area");
                    JsonElement atEl = operation.GetProperty("at");
                    int? routeIndex = operation.TryGetProperty("route_index", out JsonElement ri) ? ri.GetInt32() : null;
                    runner.Actors.MoveRoamingParty(partyId, targetArea, atEl[0].GetInt32(), atEl[1].GetInt32(), routeIndex, facts);
                    break;
                }
                case "set_roaming_state":
                {
                    string partyId = operation.GetProperty("party").GetString()!;
                    string? nextState = operation.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString() : null;
                    bool? hostile = operation.TryGetProperty("hostile", out JsonElement hEl) && hEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? hEl.GetBoolean() : null;
                    bool? passable = operation.TryGetProperty("passable", out JsonElement pEl) && pEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? pEl.GetBoolean() : null;
                    string? faction = operation.TryGetProperty("faction", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() : null;
                    runner.Actors.SetRoamingPartyState(partyId, nextState, hostile, faction, facts, passable);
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

                        runner.MovePartyToArea(targetArea, entryName, dice, facts);
                        if (operation.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String
                            && Facings.TryParse(fEl.GetString()!, out Facing parsedFacing))
                        {
                            State.Facing = parsedFacing;
                        }

                        break;
                    }

                    if (operation.TryGetProperty("at", out JsonElement tpAtEl) && tpAtEl.ValueKind == JsonValueKind.Array && tpAtEl.GetArrayLength() >= 2)
                    {
                        Definition previousArea = State.Area;
                        int tx = tpAtEl[0].GetInt32();
                        int ty = tpAtEl[1].GetInt32();
                        State.Area = targetArea;
                        State.X = tx;
                        State.Y = ty;
                        if (operation.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String
                            && Facings.TryParse(fEl.GetString()!, out Facing parsedFacing))
                        {
                            State.Facing = parsedFacing;
                        }

                        facts.Add(new ArrivedFact(targetArea.Name, State.X, State.Y, State.Facing));
                        runner.SyncTactics(dice, facts);
                        if (targetArea != previousArea)
                        {
                            runner.RaiseAreaEntered(previousArea.QualifiedId, "", dice, facts);
                        }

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
                            expiresMs = checked(State.Clock.ElapsedMs + ms);
                        }
                    }

                    State.Features.LightingOverride = new Domains.GlobalLightingOverride(name, ambient, tint, darkness, lightRadius, sun, expiresStep, expiresMs);
                    string effectLabel = string.IsNullOrWhiteSpace(name) ? "Lighting override" : name;
                    facts.Add(new TextFact($"{effectLabel} takes effect."));
                    break;
                }
                case "spawn_object":
                {
                    Definition targetArea = ResolveAreaTarget(operation, State.Area);
                    string? objId = operation.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                    string kind = operation.GetProperty("kind").GetString()!;
                    string? objName = operation.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() : null;
                    JsonElement atEl = operation.GetProperty("at");
                    int sx = atEl[0].GetInt32();
                    int sy = atEl[1].GetInt32();
                    int w = 1, h = 1;
                    if (operation.TryGetProperty("footprint", out JsonElement fpEl) && fpEl.ValueKind == JsonValueKind.Array && fpEl.GetArrayLength() == 2)
                    {
                        w = fpEl[0].GetInt32();
                        h = fpEl[1].GetInt32();
                    }

                    bool? blk = operation.TryGetProperty("blocking", out JsonElement blkEl) && blkEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? blkEl.GetBoolean() : null;
                    bool? mov = operation.TryGetProperty("movable", out JsonElement movEl) && movEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? movEl.GetBoolean() : null;
                    string? spr = operation.TryGetProperty("sprite", out JsonElement sprEl) && sprEl.ValueKind == JsonValueKind.String ? sprEl.GetString() : null;
                    bool force = operation.TryGetProperty("force", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.True;
                    List<string>? tags = operation.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array
                        ? tagsEl.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
                        : null;
                    Dictionary<string, string>? initState = null;
                    if (operation.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Object)
                    {
                        initState = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (JsonProperty kv in stEl.EnumerateObject())
                        {
                            initState[kv.Name] = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString()! : kv.Value.GetRawText();
                        }
                    }

                    if (Domains.BoardObjects.SpawnBehaviors(Rules, owner.Module, operation, objId ?? kind, out List<Sdk.Scripts.BehaviorAttachment>? behaviors) is string behaviorProblem)
                    {
                        facts.Add(new RefusedFact(behaviorProblem));
                        break;
                    }

                    if (runner.Board.Spawn(targetArea, objId, kind, objName, sx, sy, w, h, blk, mov, spr, tags, initState, force, facts, out _, behaviors) is string spawnErr)
                    {
                        facts.Add(new RefusedFact(spawnErr));
                    }

                    break;
                }
                case "set_modifier":
                {
                    if (Domains.ModifiersDomain.Set(runner.Context(dice, facts), operation) is string modifierRefusal)
                    {
                        facts.Add(new RefusedFact(modifierRefusal));
                    }

                    SyncKeyedModifiers();
                    break;
                }
                case "clear_modifier":
                {
                    Domains.ModifiersDomain.Clear(runner.Context(dice, facts), operation);
                    SyncKeyedModifiers();
                    break;
                }
                case "destroy_object":
                {
                    Definition targetArea = ResolveAreaTarget(operation, State.Area);
                    string objId = operation.GetProperty("id").GetString()!;
                    if (runner.Board.Destroy(targetArea, objId, facts) is string destroyErr)
                    {
                        facts.Add(new RefusedFact(destroyErr));
                    }

                    break;
                }
                case "slide_object":
                {
                    Definition targetArea = ResolveAreaTarget(operation, State.Area);
                    string objId = operation.GetProperty("id").GetString()!;
                    string dirText = operation.GetProperty("direction").GetString()!;
                    Facing slideDir = ResolveRelativeFacing(dirText, State.Facing);
                    int maxDist = operation.TryGetProperty("max_distance", out JsonElement mdEl) && mdEl.ValueKind == JsonValueKind.Number ? mdEl.GetInt32() : 0;
                    runner.Board.Slide(targetArea, objId, slideDir, maxDist, facts, out string? slideErr, dice);
                    if (slideErr is not null)
                    {
                        facts.Add(new RefusedFact(slideErr));
                    }

                    break;
                }
                case "attach_object":
                {
                    string objId = operation.GetProperty("id").GetString()!;
                    int? dx = operation.TryGetProperty("dx", out JsonElement dxEl) && dxEl.ValueKind == JsonValueKind.Number ? dxEl.GetInt32() : null;
                    int? dy = operation.TryGetProperty("dy", out JsonElement dyEl) && dyEl.ValueKind == JsonValueKind.Number ? dyEl.GetInt32() : null;
                    if (runner.Board.Attach(State.Area, objId, dx, dy, facts) is string attachErr)
                    {
                        facts.Add(new RefusedFact(attachErr));
                    }

                    break;
                }
                case "detach_object":
                {
                    string? objId = operation.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                    runner.Board.Detach(State.Area, objId, facts);
                    break;
                }
                case "move_actor":
                {
                    Definition targetArea = ResolveAreaTarget(operation, State.Area);
                    string actorId = operation.GetProperty("actor").GetString()!;
                    (int X, int Y)? explicitAt = operation.TryGetProperty("at", out JsonElement atEl)
                        && atEl.ValueKind == JsonValueKind.Array
                        && atEl.GetArrayLength() == 2
                            ? (atEl[0].GetInt32(), atEl[1].GetInt32())
                            : null;
                    string? direction = operation.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String
                        ? dirEl.GetString()
                        : null;
                    int steps = operation.TryGetProperty("steps", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Number
                        ? Math.Max(1, stEl.GetInt32())
                        : 1;
                    bool checkCol = !operation.TryGetProperty("check_collision", out JsonElement ccEl) || ccEl.ValueKind != JsonValueKind.False;
                    if (runner.Actors.MoveActor(targetArea, actorId, explicitAt, direction, steps, checkCol, dice, facts) is string moveActorErr)
                    {
                        facts.Add(new RefusedFact(moveActorErr));
                    }

                    break;
                }
                case "push_party":
                {
                    string dirText = operation.GetProperty("direction").GetString()!;
                    Facing pushDir = ResolveRelativeFacing(dirText, State.Facing);
                    int dist = operation.TryGetProperty("distance", out JsonElement distEl) && distEl.ValueKind == JsonValueKind.Number
                        ? Math.Max(1, distEl.GetInt32())
                        : 1;
                    string? failedText = operation.TryGetProperty("failed_text", out JsonElement ftEl) && ftEl.ValueKind == JsonValueKind.String
                        ? ftEl.GetString()
                        : null;
                    if (runner.Actors.PushParty(pushDir, dist, failedText, dice, facts) is string pushErr && string.IsNullOrWhiteSpace(failedText))
                    {
                        facts.Add(new RefusedFact(pushErr));
                    }

                    break;
                }
                case "set_actor_state":
                {
                    Definition targetArea = ResolveAreaTarget(operation, State.Area);
                    string actorId = operation.GetProperty("actor").GetString()!;
                    string? behaviorState = operation.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String
                        ? stEl.GetString()
                        : null;
                    string? spriteId = operation.TryGetProperty("sprite", out JsonElement sprEl) && sprEl.ValueKind == JsonValueKind.String
                        ? sprEl.GetString()
                        : null;
                    int? actsEvery = operation.TryGetProperty("acts_every_turns", out JsonElement aetEl) && aetEl.ValueKind == JsonValueKind.Number
                        ? aetEl.GetInt32()
                        : null;
                    string? addTag = operation.TryGetProperty("add_tag", out JsonElement addTagEl) && addTagEl.ValueKind == JsonValueKind.String
                        ? addTagEl.GetString()
                        : null;
                    string? removeTag = operation.TryGetProperty("remove_tag", out JsonElement remTagEl) && remTagEl.ValueKind == JsonValueKind.String
                        ? remTagEl.GetString()
                        : null;
                    if (runner.Actors.SetActorBehaviorState(targetArea, actorId, behaviorState, spriteId, actsEvery, facts, addTag, removeTag) is string actorStateErr)
                    {
                        facts.Add(new RefusedFact(actorStateErr));
                    }

                    break;
                }
                case "set_character_tag":
                {
                    (Character? taggedChar, _, Creature taggedCreature) = ResolveRecipient(operation);
                    string? addTag = operation.TryGetProperty("add_tag", out JsonElement addTagEl) && addTagEl.ValueKind == JsonValueKind.String
                        ? addTagEl.GetString()?.Trim()
                        : null;
                    string? removeTag = operation.TryGetProperty("remove_tag", out JsonElement remTagEl) && remTagEl.ValueKind == JsonValueKind.String
                        ? remTagEl.GetString()?.Trim()
                        : null;
                    if (!string.IsNullOrEmpty(addTag))
                    {
                        taggedChar?.Tags.Add(addTag);
                        taggedCreature.Tags.Add(addTag);
                    }

                    if (!string.IsNullOrEmpty(removeTag))
                    {
                        taggedChar?.Tags.Remove(removeTag);
                        taggedCreature.Tags.Remove(removeTag);
                    }

                    break;
                }
                case "set_object_state":
                {
                    string? explicitId = operation.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : operation.TryGetProperty("object", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.String
                            ? oEl.GetString()
                            : null;
                    bool hasBoardMutation = operation.TryGetProperty("sprite", out _)
                        || operation.TryGetProperty("kind", out _)
                        || operation.TryGetProperty("name", out _)
                        || operation.TryGetProperty("blocking", out _)
                        || operation.TryGetProperty("movable", out _)
                        || operation.TryGetProperty("add_tag", out _)
                        || operation.TryGetProperty("remove_tag", out _)
                        || operation.TryGetProperty("id", out _)
                        || operation.TryGetProperty("area", out _);
                    if (worldTarget is null && explicitId is not null && hasBoardMutation)
                    {
                        Definition targetArea = ResolveAreaTarget(operation, State.Area);
                        string? key = operation.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString() : null;
                        string? val = null;
                        if (key is not null && operation.TryGetProperty("value", out _))
                        {
                            Kernel.Expressions.Value evalVal = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(
                                Rules.Expression(owner, $"{path}.value"), CurrentScope()));
                            val = evalVal.Type switch
                            {
                                Kernel.Expressions.ExprType.Text => evalVal.Text,
                                Kernel.Expressions.ExprType.Boolean => evalVal.Boolean ? "true" : "false",
                                _ => evalVal.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            };
                        }

                        string? spr = operation.TryGetProperty("sprite", out JsonElement sprEl) && sprEl.ValueKind == JsonValueKind.String ? sprEl.GetString() : null;
                        string? objKind = operation.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString() : null;
                        string? objName = operation.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() : null;
                        bool? blk = operation.TryGetProperty("blocking", out JsonElement blkEl) && blkEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? blkEl.GetBoolean() : null;
                        bool? mov = operation.TryGetProperty("movable", out JsonElement movEl) && movEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? movEl.GetBoolean() : null;
                        string? addTag = operation.TryGetProperty("add_tag", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.String ? atEl.GetString() : null;
                        string? remTag = operation.TryGetProperty("remove_tag", out JsonElement rtEl) && rtEl.ValueKind == JsonValueKind.String ? rtEl.GetString() : null;
                        if (runner.Board.SetState(targetArea, explicitId, key, val, spr, blk, addTag, remTag, objKind, objName, mov) is string stErr)
                        {
                            facts.Add(new RefusedFact(stErr));
                        }

                        break;
                    }

                    Domains.WorldSpellOperations.ApplyWorldOperation(
                        runner, owner, operation, path, worldTarget, selfCharacter, selfMember, self, evaluator, CurrentScope(), dice, facts);
                    break;
                }
                case "move_object":
                {
                    string? explicitId = operation.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : operation.TryGetProperty("object", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.String
                            ? oEl.GetString()
                            : null;
                    if (worldTarget is null && explicitId is not null)
                    {
                        Definition targetArea = ResolveAreaTarget(operation, State.Area);
                        int? tx = null, ty = null;
                        if (operation.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() == 2)
                        {
                            tx = atEl[0].GetInt32();
                            ty = atEl[1].GetInt32();
                        }

                        Facing? dir = operation.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String
                            ? ResolveRelativeFacing(dirEl.GetString()!, State.Facing)
                            : null;
                        int steps = operation.TryGetProperty("steps", out _)
                            ? Math.Max(0, (int)decimal.Truncate(CampaignRunner.Located(owner, $"{path}.steps", () => evaluator.Evaluate(
                                Rules.Expression(owner, $"{path}.steps"), CurrentScope()).Number)))
                            : 1;
                        bool checkCol = !operation.TryGetProperty("check_collision", out JsonElement ccEl) || ccEl.ValueKind != JsonValueKind.False;
                        if (runner.Board.Move(targetArea, explicitId, tx, ty, dir, steps, checkCol, facts) is string moveErr)
                        {
                            facts.Add(new RefusedFact(moveErr));
                        }

                        break;
                    }

                    Domains.WorldSpellOperations.ApplyWorldOperation(
                        runner, owner, operation, path, worldTarget, selfCharacter, selfMember, self, evaluator, CurrentScope(), dice, facts);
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
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    string stat = operation.GetProperty("stat").GetString()!;
                    decimal delta = CampaignRunner.Located(owner, $"{path}.amount", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number);
                    if (delta != 0 && affectedCharacter is not null && CharacterMutations.ApplyAlterStat(Rules, affectedCharacter, stat, delta, out decimal after))
                    {
                        CharacterMutations.ApplyAlterStatToCreature(Rules, affectedCreature, stat, delta, out _);
                        facts.Add(new SceneStatAlteredFact(affectedMember, affectedCharacter.Name, stat, delta, after)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "set_stat":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    string stat = operation.GetProperty("stat").GetString()!;
                    decimal targetValue = CampaignRunner.Located(owner, $"{path}.value", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.value"), CurrentScope()).Number);
                    if (affectedCharacter is not null && CharacterMutations.ApplySetStat(Rules, affectedCharacter, stat, targetValue, out decimal delta, out decimal after))
                    {
                        CharacterMutations.ApplySetStatToCreature(Rules, affectedCreature, stat, targetValue, out _);
                        if (delta != 0)
                        {
                            facts.Add(new SceneStatAlteredFact(affectedMember, affectedCharacter.Name, stat, delta, after)
                            {
                                Rolls = dice.Rolls.Skip(before).ToList(),
                            });
                        }
                    }
                    else if (affectedCharacter is null)
                    {
                        CharacterMutations.ApplySetStatToCreature(Rules, affectedCreature, stat, targetValue, out _);
                    }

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

                    int applied = CharacterMutations.ApplyAlterLevel(Rules, affectedCharacter, delta, out int newLevel);
                    if (applied != 0)
                    {
                        CharacterMutations.ApplyAlterLevelToCreature(Rules, affectedCreature, null, applied, out _);
                        // Keep creature's level-track max/current synced with the character's updated track.
                        if (Rules.LevelTrack is Definition lt && affectedCharacter.Tracks.TryGetValue(lt.Id, out TrackValue? updatedTrack))
                        {
                            TrackValue ctv = affectedCreature.Track(lt.Id);
                            ctv.Max = updatedTrack.Max;
                            ctv.Current = updatedTrack.Current;
                        }

                        facts.Add(new SceneLevelAlteredFact(affectedMember, affectedCharacter.Name, applied, newLevel)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "if":
                {
                    bool holds = CampaignRunner.Located(owner, $"{path}.when", () => evaluator.Evaluate(
                        Rules.Expression(owner, $"{path}.when"), CurrentScope()).Boolean);
                    string branch = holds ? "then" : "else";
                    if (operation.TryGetProperty(branch, out JsonElement branchOps))
                    {
                        damagedNonCombat |= ApplySceneOperationList(
                            owner,
                            $"{path}.{branch}",
                            branchOps,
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
                    bool bySelf = target is null
                        || (operation.TryGetProperty("by", out JsonElement byEl) && byEl.GetString() == "self");
                    (Character? rollerCharacter, int rollerMember, Creature roller) = bySelf
                        ? (selfCharacter, selfMember, self)
                        : (character, member, target!);
                    Creature? checkTarget = bySelf ? target : self;
                    decimal bonus = operation.TryGetProperty("bonus", out _)
                        ? CampaignRunner.Located(owner, $"{path}.bonus", () => evaluator.Evaluate(
                            Rules.Expression(owner, $"{path}.bonus"), CurrentScope()).Number)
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
            }
        }

        return damagedNonCombat;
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
            Pack pack = runner.Packs.Shared || who is null ? runner.State.Inventory : who.Pack;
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

            Pack pack = runner.Packs.Shared || who is null ? runner.State.Inventory : who.Pack;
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

    private Definition DefaultCombatTrack()
    {
        Definition? combat = DefeatedRule.DefaultCombat(Rules);
        if (combat is not null && Rules.References.TryGetValue((combat, "$.track"), out Definition? combatTrack))
        {
            return combatTrack;
        }

        return Rules.Tracks.Values.First();
    }

    private void IdentifyCharacterItems(Character character, string who, List<PlayFact> facts)
    {
        for (int index = 0; index < character.Equipment.Count; index++)
        {
            ItemCopy copy = character.Equipment.CopyAt(index);
            if (!copy.Identified)
            {
                character.Equipment.SetCopy(index, copy.WithIdentified(true));
                facts.Add(new ItemIdentifiedFact(who, copy.Item, ItemProperties.UnknownName(copy.Item)));
            }
        }

        IdentifyPack(character.Pack, who, facts);
        if (runner.Packs.Shared)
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
                pack.Put(cell, copy.WithIdentified(true));
                facts.Add(new ItemIdentifiedFact(who, copy.Item, ItemProperties.UnknownName(copy.Item)));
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
                facts.Add(new ItemUncursedFact(who, copy.Item));
            }
        }

        UncursePack(character.Pack, who, facts);
        if (runner.Packs.Shared)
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
                facts.Add(new ItemUncursedFact(who, copy.Item));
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
            PartyMembers: State.Party.Select(character => character.ToCreature()),
            AreaEdge: edgeId => runner.Grid.NamedEdgeState(activeArea, edgeId),
            ActionCharge: tactics?.ActiveActionCharge ?? 0m,
            ActionHeldMs: tactics?.ActiveActionHeldMs ?? 0,
            LocateActor: (id, areaFilter) => runner.Actors.LocateForExpression(id, areaFilter, activeArea),
            OwnerOf: target => runner.AreaObjects.OwnerOf(activeArea, target),
            CountWitnesses: (radius, los) => runner.Actors.WitnessesAt(activeArea, State.X, State.Y, radius, los).Count,
            ActorInSight: actorId => runner.Actors.IsInSightOfParty(activeArea, actorId),
            ActorMemory: (entity, key) => Domains.ActorsDomain.StateOf(State.Domains).GetMemory(entity, key),
            FaultCount: filter => Domains.ActorsDomain.StateOf(State.Domains).CountFaults(filter),
            SpeakerId: runner.Asking.ResolveSpeakerId(State.PendingAsk) ?? "",
            SpeakerFaction: State.Ask.ActiveSpeakerFaction ?? "",
            SpeakerRoamingParty: State.Ask.ActiveRoamingPartyId ?? "",
            SpeakerAttitude: id => runner.Asking.SpeakerAttitude(id),
            TopicAsked: (topic, id) => runner.Asking.HasAskedTopic(topic, id),
            TopicKnown: topic => runner.Asking.IsTopicKnown(topic),
            TileAt: (x, y, areaFilter) => ResolveTileInfo(activeArea, x, y, areaFilter),
            TileAtDir: (dir, dist) => ResolveTileInfoDir(activeArea, dir, dist),
            ObjectAt: (x, y, areaFilter) => ResolveBoardObjectAt(activeArea, x, y, areaFilter),
            ObjectHasTag: (id, tag, areaFilter) => ResolveBoardObjectHasTag(activeArea, id, tag, areaFilter),
            ActorHasTag: (id, tag, areaFilter) => runner.Actors.HasTag(ResolveBoardArea(activeArea, areaFilter), id, tag),
            ObjectStateValue: (id, key, areaFilter) => ResolveBoardObjectState(activeArea, id, key, areaFilter),
            AttachedCount: () => runner.Board.AttachedIdsIn(activeArea).Count,
            IsAttached: id => runner.Board.AttachedIdsIn(activeArea).Contains(id),
            BoardGroupCount: (filter, minSize, areaFilter) => runner.Board.GroupCount(ResolveBoardArea(activeArea, areaFilter), filter, minSize),
            BoardLargestGroup: (filter, areaFilter) => runner.Board.LargestGroup(ResolveBoardArea(activeArea, areaFilter), filter),
            ActorBehaviorState: (actorId, areaFilter) => runner.Actors.BehaviorStateOf(ResolveBoardArea(activeArea, areaFilter), actorId),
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

    private Definition ResolveAreaTarget(JsonElement operation, Definition fallback)
    {
        if (operation.TryGetProperty("area", out JsonElement areaEl) && areaEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(areaEl.GetString()))
        {
            string id = areaEl.GetString()!;
            return Rules.Find(DefinitionTypes.Area, id, out _)
                ?? Rules.OfType(DefinitionTypes.Area).FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase))
                ?? fallback;
        }

        return fallback;
    }

    private static Facing ResolveRelativeFacing(string raw, Facing partyFacing) => raw.Trim().ToLowerInvariant() switch
    {
        "north" => Facing.North,
        "east" => Facing.East,
        "south" => Facing.South,
        "west" => Facing.West,
        "back" => Facings.Turn(partyFacing, 2),
        "left" => Facings.Turn(partyFacing, -1),
        "right" => Facings.Turn(partyFacing, 1),
        _ => partyFacing,
    };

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

    /// <summary>
    /// Takes a creature's tracks and conditions back onto the character, unless
    /// the creature acted on the character's own state, then forgets the timers
    /// and values of conditions the character no longer has.
    /// </summary>
    internal static void Sync(Character character, Creature creature)
    {
        if (!ReferenceEquals(creature.Durable, character.Durable))
        {
            character.Tracks.Clear();
            foreach ((string id, TrackValue value) in creature.Tracks)
            {
                character.Tracks[id] = new TrackValue { Current = value.Current, Max = value.Max };
            }

            character.Pools.Clear();
            foreach ((string id, Combat.ResourcePoolValue pool) in creature.Pools)
            {
                character.Pools[id] = new Combat.ResourcePoolValue { Current = pool.Current, Max = pool.Max };
            }

            creature.ActiveConditions.CopyInto(character.ActiveConditions);
        }
    }

    private static int RemoveItemCopies(Pack pack, Definition item, int remaining)
    {
        for (int i = pack.CopyCells.Count - 1; i >= 0 && remaining > 0; i--)
        {
            if (i >= pack.CopyCells.Count)
            {
                continue;
            }

            if (pack.CopyCells[i] is ItemCopy copy && copy.Item == item)
            {
                pack.RemoveAt(i);
                remaining--;
            }
        }

        return remaining;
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
