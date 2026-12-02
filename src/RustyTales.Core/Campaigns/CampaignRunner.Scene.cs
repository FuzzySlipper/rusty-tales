using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Expressions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    private Definition? RunSceneCheck(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        int member = evt.Json.GetProperty("member").GetInt32();
        if (member < 1 || member > _state.Party.Count)
        {
            facts.Add(new RefusedFact($"{member} is not an active party member; members are 1 to {_state.Party.Count}."));
            return null;
        }

        Character character = _state.Party[member - 1];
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
        if (result.Success && check.Json.TryGetProperty("skill", out JsonElement skill))
        {
            CharacterRules.MarkSkillUse(_rules, character, skill.GetString()!, []);
        }

        facts.Add(new SceneCheckFact(member, character.Name, check.Name, result)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        return Next(evt, result.Success ? "$.on_success" : "$.on_failure");
    }

    private Definition? RunSceneEffect(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        IEnumerable<(Character Character, int Member)> targets;
        if (evt.Json.TryGetProperty("member", out JsonElement memberValue))
        {
            int member = memberValue.GetInt32();
            if (member < 1 || member > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"{member} is not an active party member; members are 1 to {_state.Party.Count}."));
                return null;
            }

            targets = [( _state.Party[member - 1], member )];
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

    private void ApplySceneOperations(
        Definition owner,
        string operationsPath,
        JsonElement operations,
        Character character,
        int member,
        DiceRoller dice,
        List<PlayFact> facts,
        decimal? durationDays,
        Creature? caster = null,
        long? durationSteps = null,
        bool quietBasic = false)
    {
        Creature creature = character.ToCreature();
        Creature self = caster ?? creature;
        Creature? target = caster is null ? null : creature;
        Evaluator evaluator = new(_rules, dice);
        ApplySceneOperationList(
            owner,
            operationsPath,
            operations,
            character,
            member,
            creature,
            self,
            target,
            evaluator,
            dice,
            facts,
            durationDays,
            durationSteps,
            check: null,
            outer: null,
            quietBasic: quietBasic);
        SyncCharacter(character, creature);
    }

    private void ApplySceneOperationList(
        Definition owner,
        string operationsPath,
        JsonElement operations,
        Character character,
        int member,
        Creature creature,
        Creature self,
        Creature? target,
        Evaluator evaluator,
        DiceRoller dice,
        List<PlayFact> facts,
        decimal? durationDays,
        long? durationSteps,
        CheckResult? check,
        CheckResult? outer,
        bool quietBasic)
    {
        Scope CurrentScope() => SceneScope(self, target) with { Check = check, Outer = outer };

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
                    Definition track = _rules.Reference(owner, $"{path}.track");
                    string? damageType = operation.TryGetProperty("damage_type", out JsonElement typeElement) ? typeElement.GetString() : null;
                    decimal amount = Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    if (damageType is not null && amount > 0)
                    {
                        amount = Located(owner, path, () => evaluator.AdjustDamage(creature, target is null ? null : self, damageType, amount));
                    }

                    decimal applied = Located(owner, path, () => TrackOperations.Damage(evaluator, creature, track, amount));
                    facts.Add(new SceneDamageFact(member, character.Name, track, applied, creature.Track(track.Id).Current ?? 0, damageType)
                    {
                        Rolls = dice.Rolls.Skip(before).ToList(),
                    });
                    break;
                }
                case "heal":
                {
                    Definition track = _rules.Reference(owner, $"{path}.track");
                    decimal amount = Located(owner, $"{path}.amount", () => Math.Max(0, evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number));
                    decimal applied = Located(owner, path, () => TrackOperations.Heal(evaluator, creature, track, amount));
                    if (!quietBasic)
                    {
                        facts.Add(new SceneHealFact(member, character.Name, track, applied, creature.Track(track.Id).Current ?? 0)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "apply_condition":
                {
                    Definition condition = _rules.Reference(owner, $"{path}.condition");
                    if (!creature.Conditions.Contains(condition))
                    {
                        creature.Conditions.Add(condition);
                    }

                    if (durationSteps is long steps)
                    {
                        character.ConditionExpirySteps[condition] = checked(_state.ElapsedSteps + steps);
                        character.ConditionExpiryDays.Remove(condition);
                    }
                    else if (durationDays is decimal duration)
                    {
                        character.ConditionExpiryDays[condition] = checked(_state.ElapsedDays + duration);
                        character.ConditionExpirySteps.Remove(condition);
                    }
                    else
                    {
                        character.ConditionExpiryDays.Remove(condition);
                        character.ConditionExpirySteps.Remove(condition);
                    }

                    facts.Add(new SceneConditionFact(member, character.Name, condition.Name, true)
                    {
                        Rolls = dice.Rolls.Skip(before).ToList(),
                    });
                    break;
                }
                case "remove_condition":
                {
                    Definition condition = _rules.Reference(owner, $"{path}.condition");
                    character.ConditionExpiryDays.Remove(condition);
                    character.ConditionExpirySteps.Remove(condition);
                    if (creature.Conditions.Remove(condition) && !quietBasic)
                    {
                        facts.Add(new SceneConditionFact(member, character.Name, condition.Name, false)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "identify":
                {
                    IdentifyCharacterItems(character, character.Name, facts);
                    break;
                }
                case "uncurse":
                {
                    UncurseCharacterItems(character, character.Name, facts);
                    break;
                }
                case "alter_stat":
                {
                    string stat = operation.GetProperty("stat").GetString()!;
                    decimal delta = Located(owner, $"{path}.amount", () => evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number);
                    if (delta != 0 && CharacterMutations.ApplyAlterStat(_rules, character, stat, delta, out decimal after))
                    {
                        CharacterMutations.ApplyAlterStatToCreature(_rules, creature, stat, delta, out _);
                        facts.Add(new SceneStatAlteredFact(member, character.Name, stat, delta, after)
                        {
                            Rolls = dice.Rolls.Skip(before).ToList(),
                        });
                    }

                    break;
                }
                case "alter_level":
                {
                    decimal raw = Located(owner, $"{path}.amount", () => evaluator.Evaluate(
                        _rules.Expression(owner, $"{path}.amount"), CurrentScope()).Number);
                    int delta = (int)decimal.Truncate(raw);
                    int applied = CharacterMutations.ApplyAlterLevel(_rules, character, delta, out int newLevel);
                    if (applied != 0)
                    {
                        CharacterMutations.ApplyAlterLevelToCreature(_rules, creature, null, applied, out _);
                        // Keep creature's level-track max/current synced with the character's updated track.
                        if (_rules.LevelTrack is Definition lt && character.Tracks.TryGetValue(lt.Id, out TrackValue? updatedTrack))
                        {
                            TrackValue ctv = creature.Track(lt.Id);
                            ctv.Max = updatedTrack.Max;
                            ctv.Current = updatedTrack.Current;
                        }

                        facts.Add(new SceneLevelAlteredFact(member, character.Name, applied, newLevel)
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
                            self,
                            target,
                            evaluator,
                            dice,
                            facts,
                            durationDays,
                            durationSteps,
                            check,
                            outer,
                            quietBasic: false);
                    }

                    break;
                }
                case "check":
                {
                    Definition checkDef = _rules.Reference(owner, $"{path}.check");
                    bool bySelf = target is null
                        || (operation.TryGetProperty("by", out JsonElement byEl) && byEl.GetString() == "self");
                    Creature roller = bySelf ? self : target!;
                    Creature? checkTarget = bySelf ? target : self;
                    decimal bonus = operation.TryGetProperty("bonus", out _)
                        ? Located(owner, $"{path}.bonus", () => evaluator.Evaluate(
                            _rules.Expression(owner, $"{path}.bonus"), CurrentScope()).Number)
                        : 0;
                    CheckResult result = Located(owner, $"{path}.check", () => evaluator.Check(checkDef, roller, checkTarget, bonus));
                    facts.Add(new SceneCheckFact(member, character.Name, checkDef.Name, result)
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
                                self,
                                target,
                                evaluator,
                                dice,
                                facts,
                                durationDays,
                                durationSteps,
                                check: result,
                                outer: check,
                                quietBasic: false);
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
                character.Equipment.SetCopy(index, copy with { Identified = true });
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
                pack.Put(cell, copy with { Identified = true });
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
                character.Equipment.SetCopy(index, copy with { Cursed = false });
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
                pack.Put(cell, copy with { Cursed = false });
                facts.Add(new ItemUncursedFact(who, copy.Item));
            }
        }
    }

    private Scope SceneScope(Creature creature, Creature? target = null)
    {
        return new Scope(
            creature,
            target,
            Variables: _state.Variables,
            PartyItems: _state.CarriedItems,
            AreaVariables: _state.ValuesFor(_state.Area),
            PartySize: _state.Party.Count);
    }

    private static void SyncCharacter(Character character, Creature creature)
    {
        character.Tracks.Clear();
        foreach ((string id, TrackValue value) in creature.Tracks)
        {
            character.Tracks[id] = new TrackValue { Current = value.Current, Max = value.Max };
        }

        character.Conditions.Clear();
        character.Conditions.AddRange(creature.Conditions);
        foreach (Definition condition in character.ConditionExpiryDays.Keys.Where(condition => !character.Conditions.Contains(condition)).ToList())
        {
            character.ConditionExpiryDays.Remove(condition);
        }

        foreach (Definition condition in character.ConditionExpirySteps.Keys.Where(condition => !character.Conditions.Contains(condition)).ToList())
        {
            character.ConditionExpirySteps.Remove(condition);
        }
    }
}
