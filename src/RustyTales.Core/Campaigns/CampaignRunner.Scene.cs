using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    private Definition? RunSceneCheck(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement memberElement = evt.Json.GetProperty("member");
        if (memberElement.ValueKind == JsonValueKind.String)
        {
            string mode = memberElement.GetString()!;
            if (mode == "choose")
            {
                if (_state.Party.Count == 0)
                {
                    facts.Add(new RefusedFact("the active party is empty; nobody can attempt this check."));
                    return null;
                }

                _state.PendingCheck = evt;
                Definition check = _rules.Reference(evt, "$.check");
                string prompt = evt.Json.TryGetProperty("prompt", out JsonElement promptEl) && !string.IsNullOrWhiteSpace(promptEl.GetString())
                    ? promptEl.GetString()!
                    : $"Who attempts {check.Name}?";
                facts.Add(new MenuFact(prompt, CheckMemberOptions(evt)));
                return null;
            }

            // "selected": reuse the last chosen/checked active party member, falling back to 1.
            int selected = Math.Clamp(_state.SelectedMember ?? 1, 1, Math.Max(1, _state.Party.Count));
            return ResolveSceneCheck(evt, selected, dice, facts);
        }

        return ResolveSceneCheck(evt, memberElement.GetInt32(), dice, facts);
    }

    internal Definition? ResolveSceneCheck(Definition evt, int member, DiceRoller dice, List<PlayFact> facts)
    {
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not an active party member; members are 1 to {_state.Party.Count}."));
            return null;
        }

        _state.SelectedMember = member;
        Character character = _state.Party[member - 1];
        if (evt.Json.TryGetProperty("spell", out _))
        {
            Definition spell = _rules.Reference(evt, "$.spell");
            if (!TrySpendCheckSpell(character, member, spell, dice, facts))
            {
                return Next(evt, "$.on_failure");
            }
        }

        Creature creature = character.ToCreature();
        Definition check = _rules.Reference(evt, "$.check");
        Evaluator evaluator = new(_rules, dice);
        int before = dice.Rolls.Count;
        decimal modifier = evt.Json.TryGetProperty("modifier", out _)
            ? Located(evt, "$.modifier", () => evaluator.Evaluate(
                _rules.Expression(evt, "$.modifier"),
                SceneScope(creature))).Number
            : 0;
        CheckResult result = Located(evt, "$.check", () => evaluator.Check(check, creature, null, modifier));
        facts.Add(new SceneCheckFact(member, character.Name, check.Name, result)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        if (check.Json.TryGetProperty("skill", out JsonElement skill))
        {
            RecordSkillPractice(character, skill.GetString()!, result.Success, dice, facts);
        }

        return Next(evt, result.Success ? "$.on_success" : "$.on_failure");
    }

    private bool TrySpendCheckSpell(Character caster, int member, Definition spell, DiceRoller dice, List<PlayFact> facts)
    {
        if (IsAntiMagicAtParty())
        {
            facts.Add(new TextFact($"{caster.Name} tries to cast {spell.Name}, but magic fails in this anti-magic zone."));
            return false;
        }

        if (!caster.Spells.Contains(spell))
        {
            facts.Add(new TextFact($"{caster.Name} does not know {spell.Name}."));
            return false;
        }

        bool needsPreparing = CharacterRules.NeedsPreparing(_rules, caster, spell);
        List<Definition> preparedLeft = needsPreparing ? CharacterRules.PreparedLeft(_rules, caster) : [];
        if (needsPreparing && !preparedLeft.Contains(spell))
        {
            facts.Add(new TextFact($"{caster.Name} has no prepared copy of {spell.Name} left."));
            return false;
        }

        Creature casterCreature = caster.ToCreature();
        Evaluator evaluator = new(_rules, dice);
        List<(Definition Track, decimal Amount)> prices = [];
        if (spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            foreach (JsonProperty entry in cost.EnumerateObject())
            {
                Definition track = _rules.Reference(spell, $"$.cost.{entry.Name}");
                decimal amount = Located(spell, $"$.cost.{entry.Name}", () => Math.Max(0, evaluator.Evaluate(
                    _rules.Expression(spell, $"$.cost.{entry.Name}"), new Scope(casterCreature, null)).Number));
                decimal left = evaluator.TrackCurrent(casterCreature, track);
                if (left < amount)
                {
                    facts.Add(new TextFact($"{caster.Name} lacks enough {track.Name.ToLowerInvariant()} to cast {spell.Name} ({left} left, needs {amount})."));
                    return false;
                }

                prices.Add((track, amount));
            }
        }

        List<(Definition Track, decimal Amount, decimal Left)> spent = [];
        foreach ((Definition track, decimal amount) in prices)
        {
            if (amount <= 0)
            {
                continue;
            }

            decimal current = evaluator.TrackCurrent(casterCreature, track);
            decimal next = current - amount;
            casterCreature.Track(track.Id).Current = next;
            spent.Add((track, amount, next));
        }

        if (spent.Count > 0)
        {
            SyncCharacter(caster, casterCreature);
        }

        if (needsPreparing)
        {
            preparedLeft.Remove(spell);
            caster.Prepared = preparedLeft;
        }

        facts.Add(new SpellCastFact(member, caster.Name, spell, null, null, spent));
        RecordSpellSkillPractice(caster, spell, dice, facts);
        return true;
    }

    internal List<(int Number, string Label)> CheckMemberOptions(Definition checkEvt)
    {
        Definition? requiredSpell = checkEvt.Json.TryGetProperty("spell", out _) ? _rules.Reference(checkEvt, "$.spell") : null;
        List<(int Number, string Label)> options = [];
        for (int index = 0; index < _state.Party.Count; index++)
        {
            Character c = _state.Party[index];
            string cls = string.IsNullOrWhiteSpace(c.ClassText) ? $"Level {c.Level}" : c.ClassText;
            string suffix = "";
            if (requiredSpell is not null)
            {
                if (!c.Spells.Contains(requiredSpell))
                {
                    suffix = $" (does not know {requiredSpell.Name})";
                }
                else if (Spells.FieldSpellProblem(c, requiredSpell) is not null)
                {
                    suffix = " (no slots)";
                }
                else
                {
                    suffix = $" (ready: {requiredSpell.Name})";
                }
            }

            options.Add((index + 1, $"{c.Name} ({cls}){suffix}"));
        }

        return options;
    }

    private Definition? RunSceneEffect(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        IEnumerable<(Character Character, int Member)> targets;
        if (evt.Json.TryGetProperty("member", out JsonElement memberValue))
        {
            int member;
            if (memberValue.ValueKind == JsonValueKind.String && memberValue.GetString() == "selected")
            {
                if (_state.Party.Count == 0)
                {
                    facts.Add(new RefusedFact("the active party is empty."));
                    return null;
                }

                member = Math.Clamp(_state.SelectedMember ?? 1, 1, _state.Party.Count);
            }
            else
            {
                member = memberValue.GetInt32();
                if (member < 1 || member > _state.Party.Count)
                {
                    facts.Add(new RefusedFact($"{member} is not an active party member; members are 1 to {_state.Party.Count}."));
                    return null;
                }
            }

            targets = [(_state.Party[member - 1], member)];
        }
        else
        {
            targets = _state.Party.Select((character, index) => (character, index + 1)).ToList();
        }

        JsonElement operations = evt.Json.GetProperty("operations");
        foreach ((Character character, int member) in targets)
        {
            ApplySceneOperations(evt, "$.operations", operations, character, member, dice, facts, null);
        }

        return Next(evt, "$.next");
    }

    internal void ApplySceneOperations(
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
        HeldItem? item = null)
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
        Evaluator evaluator = new(_rules, dice);
        ApplySceneOperationList(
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
            item: item);
        SyncCharacter(character, creature);
        if (hasCaster && !sameCharacter)
        {
            SyncCharacter(casterCharacter!, self);
        }
    }

    /// <summary>
    /// Runs <paramref name="operations"/> on a creature that is no party member (a tactical
    /// body's monster member): its tracks and conditions are <paramref name="creature"/>'s
    /// durable state. Operations that need a character (identify, uncurse, alter_stat,
    /// alter_level) do nothing to it.
    /// </summary>
    internal void ApplyCreatureOperations(Definition owner, string operationsPath, JsonElement operations, Creature creature, DiceRoller dice, List<PlayFact> facts)
    {
        Evaluator evaluator = new(_rules, dice);
        ApplySceneOperationList(owner, operationsPath, operations, null, 0, creature, null, 0, creature, null, evaluator, dice, facts, null, null, check: null, outer: null, quietBasic: false);
    }

    private void ApplySceneOperationList(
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
        HeldItem? item = null)
    {
        Scope CurrentScope() => SceneScope(self, target) with { Check = check, Outer = outer, Item = item?.Seen };

        (Character? AffectedCharacter, int AffectedMember, Creature AffectedCreature) ResolveRecipient(JsonElement operation)
        {
            bool targetsSelf = target is null
                || (operation.TryGetProperty("to", out JsonElement toEl) && toEl.GetString() == "self");
            return targetsSelf
                ? (selfCharacter, selfMember, self)
                : (character, member, creature);
        }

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
                    Definition track = _rules.Reference(owner, $"{path}.track");
                    string? damageType = operation.TryGetProperty("damage_type", out JsonElement typeElement) ? typeElement.GetString() : null;
                    decimal amount = Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    if (damageType is not null && amount > 0)
                    {
                        amount = Located(owner, path, () => evaluator.AdjustDamage(affectedCreature, target is null ? null : self, damageType, amount));
                    }

                    decimal applied = Located(owner, path, () => TrackOperations.Damage(evaluator, affectedCreature, track, amount));
                    facts.Add(new SceneDamageFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, applied, affectedCreature.Track(track.Id).Current ?? 0, damageType)
                    {
                        Rolls = dice.Rolls.Skip(before).ToList(),
                    });
                    break;
                }
                case "heal":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition track = _rules.Reference(owner, $"{path}.track");
                    decimal amount = Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    decimal applied = Located(owner, path, () => TrackOperations.Heal(evaluator, affectedCreature, track, amount));
                    if (!quietBasic)
                    {
                        facts.Add(new SceneHealFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, track, applied, affectedCreature.Track(track.Id).Current ?? 0)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "apply_condition":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition condition = _rules.Reference(owner, $"{path}.condition");
                    if (!affectedCreature.Conditions.Contains(condition))
                    {
                        affectedCreature.Conditions.Add(condition);
                    }

                    DurableCombatantState timers = affectedCharacter?.Durable ?? affectedCreature.Durable;
                    timers.ConditionExpiryDays.Remove(condition);
                    timers.ConditionExpirySteps.Remove(condition);
                    timers.ConditionExpiryMs.Remove(condition);
                    if (operation.TryGetProperty("duration_ms", out _))
                    {
                        // The operation's own clock duration: it ends when the game clock reaches it.
                        decimal ms = Located(owner, $"{path}.duration_ms", () => Math.Max(0, evaluator.Evaluate(_rules.Expression(owner, $"{path}.duration_ms"), CurrentScope()).Number));
                        timers.ConditionExpiryMs[condition] = checked(_state.Clock.ElapsedMs + (long)Math.Ceiling(ms));
                    }
                    else if (durationSteps is long steps)
                    {
                        timers.ConditionExpirySteps[condition] = checked(_state.ElapsedSteps + steps);
                    }
                    else if (durationDays is decimal duration)
                    {
                        timers.ConditionExpiryDays[condition] = checked(_state.ElapsedDays + duration);
                    }

                    facts.Add(new SceneConditionFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, condition.Name, true)
                    {
                        Rolls = dice.Rolls.Skip(before).ToList(),
                    });
                    break;
                }
                case "remove_condition":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    Definition condition = _rules.Reference(owner, $"{path}.condition");
                    DurableCombatantState timers = affectedCharacter?.Durable ?? affectedCreature.Durable;
                    timers.ConditionExpiryDays.Remove(condition);
                    timers.ConditionExpirySteps.Remove(condition);
                    timers.ConditionExpiryMs.Remove(condition);
                    if (affectedCreature.Conditions.Remove(condition) && !quietBasic)
                    {
                        facts.Add(new SceneConditionFact(affectedMember, affectedCharacter?.Name ?? affectedCreature.Label, condition.Name, false)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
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
                case "set_item_state":
                {
                    if (item?.Copy is not ItemCopy held)
                    {
                        break;
                    }

                    string key = operation.GetProperty("state").GetString()!;
                    Kernel.Expressions.Value value = Located(owner, $"{path}.value", () => evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.value"), CurrentScope()));
                    if (held.Carries(key) && held.State[key] != value)
                    {
                        item.Set(held.With(key, value));
                        facts.Add(new ItemStateFact(selfCharacter?.Name ?? self.Label, held.DisplayName, key, value)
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
                    decimal delta = Located(owner, $"{path}.amount", () => evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number);
                    if (delta != 0 && affectedCharacter is not null && CharacterMutations.ApplyAlterStat(_rules, affectedCharacter, stat, delta, out decimal after))
                    {
                        CharacterMutations.ApplyAlterStatToCreature(_rules, affectedCreature, stat, delta, out _);
                        facts.Add(new SceneStatAlteredFact(affectedMember, affectedCharacter.Name, stat, delta, after)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "alter_level":
                {
                    (Character? affectedCharacter, int affectedMember, Creature affectedCreature) = ResolveRecipient(operation);
                    decimal raw = Located(owner, $"{path}.amount", () => evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number);
                    int delta = (int)decimal.Truncate(raw);
                    if (affectedCharacter is null)
                    {
                        break;
                    }

                    int applied = CharacterMutations.ApplyAlterLevel(_rules, affectedCharacter, delta, out int newLevel);
                    if (applied != 0)
                    {
                        CharacterMutations.ApplyAlterLevelToCreature(_rules, affectedCreature, null, applied, out _);
                        // Keep creature's level-track max/current synced with the character's updated track.
                        if (_rules.LevelTrack is Definition lt && affectedCharacter.Tracks.TryGetValue(lt.Id, out TrackValue? updatedTrack))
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
                    bool holds = Located(owner, $"{path}.when", () => evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.when"), CurrentScope()).Boolean);
                    string branch = holds ? "then" : "else";
                    if (operation.TryGetProperty(branch, out JsonElement branchOps))
                    {
                        ApplySceneOperationList(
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
                            item: item);
                    }

                    break;
                }
                case "check":
                {
                    Definition checkDef = _rules.Reference(owner, $"{path}.check");
                    bool bySelf = target is null
                        || (operation.TryGetProperty("by", out JsonElement byEl) && byEl.GetString() == "self");
                    (Character? rollerCharacter, int rollerMember, Creature roller) = bySelf
                        ? (selfCharacter, selfMember, self)
                        : (character, member, target!);
                    Creature? checkTarget = bySelf ? target : self;
                    decimal bonus = operation.TryGetProperty("bonus", out _)
                        ? Located(owner, $"{path}.bonus", () => evaluator.Evaluate(
                            _rules.Expression(owner, $"{path}.bonus"), CurrentScope()).Number)
                        : 0;
                    CheckResult result = Located(owner, $"{path}.check", () => evaluator.Check(checkDef, roller, checkTarget, bonus));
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
                            ApplySceneOperationList(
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
                                item: item);
                        }
                    }

                    break;
                }
            }
        }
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
        if (Packs.Shared)
        {
            IdentifyPack(_state.Inventory, who, facts);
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
        if (Packs.Shared)
        {
            UncursePack(_state.Inventory, who, facts);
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

    internal Scope SceneScope(Creature? creature = null, Creature? target = null, Definition? area = null)
    {
        return new Scope(
            creature,
            target,
            Variables: _state.Variables,
            PartyItems: _state.CarriedCopies,
            AreaVariables: _state.ValuesFor(area ?? _state.Area),
            PartySize: _state.Party.Count,
            PartyFacing: Facings.Name(_state.Facing),
            CampaignSteps: _state.ElapsedSteps,
            CampaignDays: _state.ElapsedDays,
            PartyMembers: _state.Party.Select(character => character.ToCreature()));
    }

    /// <summary>
    /// Takes a creature's tracks and conditions back onto the character, unless
    /// the creature acted on the character's own state, then forgets the timers
    /// and values of conditions the character no longer has.
    /// </summary>
    internal static void SyncCharacter(Character character, Creature creature)
    {
        if (!ReferenceEquals(creature.Durable, character.Durable))
        {
            character.Tracks.Clear();
            foreach ((string id, TrackValue value) in creature.Tracks)
            {
                character.Tracks[id] = new TrackValue { Current = value.Current, Max = value.Max };
            }

            character.Conditions.Clear();
            character.Conditions.AddRange(creature.Conditions);
        }

        character.Durable.DropLostConditions();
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
}
