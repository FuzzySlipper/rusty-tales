using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Characters;

/// <summary>Result of applying a structural character class change (reclass or free change_class).</summary>
public sealed record ReclassResult(
    Definition PreviousClass,
    Definition NewClass,
    int PreviousLevel,
    int AgeAdded,
    int NewAge,
    IReadOnlyList<Definition> Unequipped,
    decimal PreviousExperience = 0);

/// <summary>Options controlling an out-of-training or ruleset-driven class change.</summary>
public sealed record ChangeClassOptions(
    bool RequireConfig = false,
    bool BypassRequirements = false,
    bool? KeepHp = null,
    bool? KeepSpells = null,
    bool ResetExperience = true,
    bool ForceUnequipCursed = false,
    int? AgeYears = null,
    IReadOnlyList<string>? Features = null,
    bool? UnequipAllNonCursed = null);

/// <summary>
/// Edition-neutral permanent structural mutations on characters and live combat
/// creatures: <c>alter_stat</c>, <c>alter_level</c> (level drain), and
/// Wizardry-style <c>reclass</c>.
/// </summary>
public static class CharacterMutations
{
    /// <summary>
    /// Permanently adjusts an attribute (clamped to its [min, max]), a track
    /// maximum (<c>max_&lt;track&gt;</c>), a numeric derived stat bonus, or
    /// character <c>age</c>.
    /// </summary>
    public static bool ApplyAlterStat(RuleSet rules, Character character, string stat, decimal delta, out decimal after)
    {
        if (stat == "age")
        {
            int nextAge = Math.Max(0, character.Age + (int)decimal.Truncate(delta));
            character.Age = nextAge;
            after = nextAge;
            return true;
        }

        if (rules.Stats.TryGetValue(stat, out Stat? definition) && definition.IsAttribute)
        {
            decimal min = definition.Definition.Json.GetProperty("min").GetDecimal();
            decimal max = definition.Definition.Json.GetProperty("max").GetDecimal();
            decimal current = character.Attributes.GetValueOrDefault(stat, min);
            decimal next = Math.Clamp(current + delta, min, max);
            character.Attributes[stat] = next;
            after = next;
            return true;
        }

        if (rules.TryTrack(stat, out Definition? track, out bool maximum) && maximum && track is not null)
        {
            TrackValue tv = character.Tracks.TryGetValue(track.Id, out TrackValue? existing)
                ? existing
                : (character.Tracks[track.Id] = new TrackValue());
            decimal baseMax = tv.Max ?? new Evaluator(rules, null).TrackMax(character.ToCreature(), track);
            decimal nextMax = Math.Max(1, baseMax + delta);
            tv.Max = nextMax;
            if (tv.Current is decimal current && current > nextMax)
            {
                tv.Current = nextMax;
            }

            after = nextMax;
            return true;
        }

        if (rules.Stats.TryGetValue(stat, out Stat? derived) && !derived.IsAttribute && derived.Type == ExprType.Number)
        {
            decimal nextBonus = character.StatBonuses.GetValueOrDefault(stat) + delta;
            if (nextBonus == 0)
            {
                character.StatBonuses.Remove(stat);
            }
            else
            {
                character.StatBonuses[stat] = nextBonus;
            }

            after = new Evaluator(rules, null).Stat(character.ToCreature(), stat).Number;
            return true;
        }

        after = 0;
        return false;
    }

    /// <summary>
    /// Sets an attribute (clamped to its [min, max]), a track maximum (<c>max_&lt;track&gt;</c>),
    /// a numeric derived stat bonus, or character <c>age</c> directly to <paramref name="value"/>.
    /// </summary>
    public static bool ApplySetStat(RuleSet rules, Character character, string stat, decimal value, out decimal delta, out decimal after)
    {
        if (stat == "age")
        {
            int before = character.Age;
            int nextAge = Math.Max(0, (int)decimal.Truncate(value));
            character.Age = nextAge;
            after = nextAge;
            delta = nextAge - before;
            return true;
        }

        if (rules.Stats.TryGetValue(stat, out Stat? definition) && definition.IsAttribute)
        {
            decimal min = definition.Definition.Json.GetProperty("min").GetDecimal();
            decimal max = definition.Definition.Json.GetProperty("max").GetDecimal();
            decimal before = character.Attributes.GetValueOrDefault(stat, min);
            decimal next = Math.Clamp(value, min, max);
            character.Attributes[stat] = next;
            after = next;
            delta = next - before;
            return true;
        }

        if (rules.TryTrack(stat, out Definition? track, out bool maximum) && maximum && track is not null)
        {
            TrackValue tv = character.Tracks.TryGetValue(track.Id, out TrackValue? existing)
                ? existing
                : (character.Tracks[track.Id] = new TrackValue());
            decimal before = tv.Max ?? new Evaluator(rules, null).TrackMax(character.ToCreature(), track);
            decimal nextMax = Math.Max(1, value);
            tv.Max = nextMax;
            if (tv.Current is decimal current && current > nextMax)
            {
                tv.Current = nextMax;
            }

            after = nextMax;
            delta = nextMax - before;
            return true;
        }

        if (rules.Stats.TryGetValue(stat, out Stat? derived) && !derived.IsAttribute && derived.Type == ExprType.Number)
        {
            decimal beforeBonus = character.StatBonuses.GetValueOrDefault(stat);
            if (value == 0)
            {
                character.StatBonuses.Remove(stat);
            }
            else
            {
                character.StatBonuses[stat] = value;
            }

            after = new Evaluator(rules, null).Stat(character.ToCreature(), stat).Number;
            delta = value - beforeBonus;
            return true;
        }

        delta = 0;
        after = 0;
        return false;
    }

    /// <summary>Applies <c>set_stat</c> immediately to an in-combat/tactical <see cref="Creature"/>.</summary>
    public static bool ApplySetStatToCreature(RuleSet rules, Creature creature, string stat, decimal value, out decimal after)
    {
        if (stat == "age")
        {
            int nextAge = Math.Max(0, (int)decimal.Truncate(value));
            creature.Age = nextAge;
            after = nextAge;
            return true;
        }

        if (rules.Stats.TryGetValue(stat, out Stat? definition) && definition.IsAttribute)
        {
            decimal min = definition.Definition.Json.GetProperty("min").GetDecimal();
            decimal max = definition.Definition.Json.GetProperty("max").GetDecimal();
            decimal next = Math.Clamp(value, min, max);
            creature.Values[stat] = next;
            after = next;
            return true;
        }

        if (rules.TryTrack(stat, out Definition? track, out bool maximum) && maximum && track is not null)
        {
            TrackValue tv = creature.Track(track.Id);
            decimal nextMax = Math.Max(1, value);
            tv.Max = nextMax;
            if (tv.Current is decimal current && current > nextMax)
            {
                tv.Current = nextMax;
            }

            after = nextMax;
            return true;
        }

        if (rules.Stats.TryGetValue(stat, out Stat? derived) && !derived.IsAttribute && derived.Type == ExprType.Number)
        {
            if (value == 0)
            {
                creature.AdvancementBonuses.Remove(stat);
            }
            else
            {
                creature.AdvancementBonuses[stat] = value;
            }

            after = new Evaluator(rules, null).Stat(creature, stat).Number;
            return true;
        }

        after = 0;
        return false;
    }

    /// <summary>
    /// Applies <c>alter_stat</c> immediately to an in-combat <see cref="Creature"/>
    /// so subsequent checks and damage rolls reflect the change during the fight,
    /// returning both the resulting value and the actual clamped delta applied.
    /// </summary>
    public static bool ApplyAlterStatToCreature(RuleSet rules, Creature creature, string stat, decimal delta, out decimal after, out decimal appliedDelta)
    {
        if (stat == "age")
        {
            int beforeAge = creature.Age;
            int nextAge = Math.Max(0, beforeAge + (int)decimal.Truncate(delta));
            creature.Age = nextAge;
            after = nextAge;
            appliedDelta = nextAge - beforeAge;
            return true;
        }

        if (rules.Stats.TryGetValue(stat, out Stat? definition) && definition.IsAttribute)
        {
            decimal min = definition.Definition.Json.GetProperty("min").GetDecimal();
            decimal max = definition.Definition.Json.GetProperty("max").GetDecimal();
            decimal fallback = definition.Definition.Json.TryGetProperty("default", out JsonElement def) ? def.GetDecimal() : min;
            decimal current = creature.Values.GetValueOrDefault(stat, fallback);
            decimal next = Math.Clamp(current + delta, min, max);
            creature.Values[stat] = next;
            after = next;
            appliedDelta = next - current;
            return true;
        }

        if (rules.TryTrack(stat, out Definition? track, out bool maximum) && maximum && track is not null)
        {
            TrackValue tv = creature.Track(track.Id);
            decimal baseMax = tv.Max ?? new Evaluator(rules, null).TrackMax(creature, track);
            decimal nextMax = Math.Max(1, baseMax + delta);
            tv.Max = nextMax;
            if (tv.Current is decimal current && current > nextMax)
            {
                tv.Current = nextMax;
            }

            after = nextMax;
            appliedDelta = nextMax - baseMax;
            return true;
        }

        if (rules.Stats.TryGetValue(stat, out Stat? derived) && !derived.IsAttribute && derived.Type == ExprType.Number)
        {
            decimal nextBonus = creature.AdvancementBonuses.GetValueOrDefault(stat) + delta;
            if (nextBonus == 0)
            {
                creature.AdvancementBonuses.Remove(stat);
            }
            else
            {
                creature.AdvancementBonuses[stat] = nextBonus;
            }

            after = new Evaluator(rules, null).Stat(creature, stat).Number;
            appliedDelta = delta;
            return true;
        }

        after = 0;
        appliedDelta = 0;
        return false;
    }

    public static bool ApplyAlterStatToCreature(RuleSet rules, Creature creature, string stat, decimal delta, out decimal after) =>
        ApplyAlterStatToCreature(rules, creature, stat, delta, out after, out _);

    /// <summary>
    /// Permanently lowers a character's class levels by <paramref name="delta"/>
    /// (when negative), down to level 1, updating the level track maximum,
    /// reversing level boosts on popped levels, and lowering experience to match
    /// the new level threshold. Returns the actual delta applied (0 or negative).
    /// </summary>
    public static int ApplyAlterLevel(RuleSet rules, Character character, int delta, out int newLevel)
    {
        if (delta >= 0 || character.Levels.Count <= 1)
        {
            newLevel = character.Level;
            return 0;
        }

        int remove = Math.Min(-delta, character.Levels.Count - 1);
        decimal lostGain = 0;
        for (int i = 0; i < remove; i++)
        {
            LevelTaken popped = character.Levels[^1];
            character.Levels.RemoveAt(character.Levels.Count - 1);
            lostGain += popped.Gain;
            ReverseBoosts(rules, character, popped.Boosts);
        }

        if (rules.LevelTrack is Definition levelTrack && lostGain > 0 && character.Tracks.TryGetValue(levelTrack.Id, out TrackValue? tv))
        {
            if (tv.Max is decimal ownMax)
            {
                decimal nextMax = Math.Max(1, ownMax - lostGain);
                tv.Max = nextMax;
                if (tv.Current is decimal cur && cur > nextMax)
                {
                    tv.Current = nextMax;
                }
            }
        }

        ClampExperienceToCurrentLevels(rules, character);
        newLevel = character.Level;
        return -remove;
    }

    /// <summary>
    /// Applies <c>alter_level</c> immediately to an in-combat <see cref="Creature"/>
    /// (and scales its level track maximum proportionally) without mutating any
    /// underlying <see cref="Character"/> until combat syncs.
    /// </summary>
    public static int ApplyAlterLevelToCreature(RuleSet rules, Creature creature, Character? backing, int delta, out int newLevel)
    {
        int currentLevel = creature.Level ?? 1;
        if (delta >= 0 || currentLevel <= 1)
        {
            newLevel = currentLevel;
            return 0;
        }

        int remove = Math.Min(-delta, currentLevel - 1);
        int targetLevel = currentLevel - remove;
        decimal lostGain = 0;
        if (backing is not null && backing.Levels.Count >= currentLevel)
        {
            for (int i = 0; i < remove; i++)
            {
                int idx = currentLevel - 1 - i;
                if (idx >= 0 && idx < backing.Levels.Count)
                {
                    lostGain += backing.Levels[idx].Gain;
                }
            }
        }
        else if (rules.LevelTrack is Definition lt && creature.Tracks.TryGetValue(lt.Id, out TrackValue? existing) && existing.Max is decimal m)
        {
            lostGain = decimal.Truncate(m * remove / currentLevel);
        }

        creature.Level = targetLevel;
        for (int i = 0; i < remove && creature.LevelsTaken.Count > 1; i++)
        {
            (Definition cls, _) = creature.LevelsTaken[^1];
            creature.LevelsTaken.RemoveAt(creature.LevelsTaken.Count - 1);
            if (creature.ClassLevels.TryGetValue(cls, out int clsLevel))
            {
                if (clsLevel <= 1 && creature.ClassLevels.Count > 1)
                {
                    creature.ClassLevels.Remove(cls);
                }
                else
                {
                    creature.ClassLevels[cls] = Math.Max(1, clsLevel - 1);
                }
            }
        }

        if (creature.LevelsTaken.Count == 0 && creature.Class is Definition onlyClass)
        {
            creature.ClassLevels[onlyClass] = targetLevel;
        }

        if (rules.LevelTrack is Definition levelTrack && lostGain > 0 && creature.Tracks.TryGetValue(levelTrack.Id, out TrackValue? tv) && tv.Max is decimal ownMax)
        {
            decimal nextMax = Math.Max(1, ownMax - lostGain);
            tv.Max = nextMax;
            if (tv.Current is decimal cur && cur > nextMax)
            {
                tv.Current = nextMax;
            }
        }

        newLevel = targetLevel;
        return -remove;
    }

    /// <summary>
    /// Checks whether <paramref name="character"/> may reclass into
    /// <paramref name="newClass"/> under <c>advancement.reclass</c> and
    /// applies the class switch: resets to level 1 in the new class, keeps or
    /// rerolls HP and spells per policy, unequips forbidden gear into pack,
    /// and ages the character.
    /// </summary>
    public static ReclassResult? Reclass(
        RuleSet rules,
        Character character,
        Definition newClass,
        Pack? sharedPack,
        DiceRoller dice,
        List<ModuleDiagnostic> problems,
        IReadOnlyList<string>? features = null,
        int packColumns = Campaigns.PackRules.DefaultColumns,
        int packSpaces = Campaigns.PackRules.DefaultSpaces)
    {
        return ChangeClass(rules, character, newClass, sharedPack, dice, problems, new ChangeClassOptions(RequireConfig: true, Features: features), packColumns, packSpaces);
    }

    /// <summary>
    /// Generic out-of-training or trainer-driven class change: validates eligibility
    /// (unless bypassed), resets to level 1 in <paramref name="newClass"/>, optionally
    /// resets experience, retains or rerolls HP and spells, unequips ineligible items
    /// into pack, and ages the character.
    /// </summary>
    public static ReclassResult? ChangeClass(
        RuleSet rules,
        Character character,
        Definition newClass,
        Pack? sharedPack,
        DiceRoller dice,
        List<ModuleDiagnostic> problems,
        ChangeClassOptions? options = null,
        int packColumns = Campaigns.PackRules.DefaultColumns,
        int packSpaces = Campaigns.PackRules.DefaultSpaces)
    {
        options ??= new ChangeClassOptions();
        bool hasReclass = rules.Advancement is Definition advancement && advancement.Json.TryGetProperty("reclass", out JsonElement reclass);
        if (!hasReclass && options.RequireConfig)
        {
            problems.Add(new ModuleDiagnostic("character.reclass", "This ruleset does not configure advancement.reclass."));
            return null;
        }

        if (character.Class is not Definition previousClass)
        {
            problems.Add(new ModuleDiagnostic("character.reclass", $"{character.Name} has no class to change from."));
            return null;
        }

        if (previousClass == newClass && character.ClassLevels().Count == 1)
        {
            problems.Add(new ModuleDiagnostic("character.reclass", $"{character.Name} is already a {newClass.Name}."));
            return null;
        }

        Evaluator evaluator = new(rules, dice);
        if (!options.BypassRequirements)
        {
            if (character.Race is Definition race && race.Json.TryGetProperty("classes", out JsonElement allowed))
            {
                bool permitted = false;
                for (int index = 0; index < allowed.GetArrayLength(); index++)
                {
                    if (rules.Reference(race, $"$.classes[{index}]") == newClass)
                    {
                        permitted = true;
                        break;
                    }
                }

                if (!permitted)
                {
                    problems.Add(new ModuleDiagnostic("character.reclass", $"{race.Name} characters cannot become {newClass.Name}."));
                    return null;
                }
            }

            if (newClass.Json.TryGetProperty("requirements", out JsonElement requirements))
            {
                foreach (JsonProperty requirement in requirements.EnumerateObject())
                {
                    decimal needed = requirement.Value.GetDecimal();
                    decimal score = character.Attributes.GetValueOrDefault(requirement.Name);
                    if (score < needed)
                    {
                        problems.Add(new ModuleDiagnostic("character.reclass",
                            $"{character.Name} needs {requirement.Name} {needed} to become {newClass.Name} (currently {score})."));
                    }
                }
            }

            if (hasReclass && rules.Advancement is Definition advDef && advDef.Json.TryGetProperty("reclass", out JsonElement rcWhen) && rcWhen.TryGetProperty("when", out _)
                && !evaluator.Evaluate(rules.Expression(advDef, "$.reclass.when"), new Scope(character.ToCreature(), null, Class: newClass, ClassLevel: 1)).Boolean)
            {
                problems.Add(new ModuleDiagnostic("character.reclass", $"{character.Name} does not meet the requirements to become {newClass.Name}."));
            }

            if (problems.Count > 0)
            {
                return null;
            }
        }

        JsonElement reclassConfig = default;
        bool hasReclassObj = rules.Advancement is Definition advCfg && advCfg.Json.TryGetProperty("reclass", out reclassConfig);
        bool defaultUnequipAllNonCursed = hasReclassObj
            && reclassConfig.TryGetProperty("unequip_all_non_cursed", out JsonElement uancEl)
            && uancEl.ValueKind == JsonValueKind.True;
        bool unequipAllNonCursed = options.UnequipAllNonCursed ?? defaultUnequipAllNonCursed;

        // Collect items to unequip into the pack: either all non-cursed equipped gear (retaining cursed items)
        // when unequip_all_non_cursed is enabled, or only items the new class cannot wear (default).
        Character probe = character.Copy();
        probe.Levels.Clear();
        probe.Levels.Add(new LevelTaken(newClass, 1, []));
        probe.LeftClasses.Clear();
        List<int> unequipIndices = [];
        for (int index = 0; index < character.Equipment.Count; index++)
        {
            ItemCopy copy = character.Equipment.CopyAt(index);
            if (unequipAllNonCursed)
            {
                if (!copy.Cursed)
                {
                    unequipIndices.Add(index);
                }
                else if (options.ForceUnequipCursed && CharacterRules.EquipmentProblem(rules, probe, copy) is not null)
                {
                    unequipIndices.Add(index);
                }

                continue;
            }

            if (CharacterRules.EquipmentProblem(rules, probe, copy) is not null)
            {
                if (copy.Cursed && !options.ForceUnequipCursed)
                {
                    problems.Add(new ModuleDiagnostic("character.reclass",
                        $"{character.Name} cannot unequip cursed {copy.Item.Name}, which {newClass.Name} cannot wear."));
                    return null;
                }

                unequipIndices.Add(index);
            }
        }

        bool defaultKeepHp = !hasReclassObj || !reclassConfig.TryGetProperty("keep_hp", out JsonElement keepHpEl) || keepHpEl.GetBoolean();
        bool defaultKeepSpells = !hasReclassObj || !reclassConfig.TryGetProperty("keep_spells", out JsonElement keepSpellsEl) || keepSpellsEl.GetBoolean();
        bool keepHp = options.KeepHp ?? defaultKeepHp;
        bool keepSpells = options.KeepSpells ?? defaultKeepSpells;

        int previousLevel = character.Level;
        decimal previousExperience = character.Experience;
        int ageAdded = 0;
        if (options.AgeYears is int explicitAge)
        {
            ageAdded = Math.Max(0, explicitAge);
        }
        else if (hasReclassObj && rules.Advancement is Definition advAge && reclassConfig.TryGetProperty("age_years", out _))
        {
            decimal years = evaluator.Evaluate(rules.Expression(advAge, "$.reclass.age_years"), new Scope(character.ToCreature(), null, Class: newClass)).Number;
            ageAdded = Math.Max(0, (int)decimal.Truncate(years));
        }

        // Preserve creation-level features on Levels[0] that satisfy CreationGrants, dropping class-specific grants,
        // and resolve the new class's own level-1 grants/choices so the resulting character passes CharacterFile.Read (R12002-5).
        List<Definition> keptFeatures = [];
        if (character.Levels.Count > 0 && character.Levels[0].Features.Count > 0)
        {
            List<Grant> creationGrants = CharacterRules.CreationGrants(character.Creation, character.Lifepath is null);
            List<Definition> pool = [.. character.Levels[0].Features];
            foreach (Grant grant in creationGrants)
            {
                int taken = 0;
                for (int i = 0; i < pool.Count && taken < grant.Count; i++)
                {
                    if (grant.Takes(pool[i]))
                    {
                        keptFeatures.Add(pool[i]);
                        pool.RemoveAt(i);
                        i--;
                        taken++;
                    }
                }
            }
        }

        // Check & resolve target class level-1 grants on the probe before mutating character.
        List<Definition> targetLevel1Features = [];
        List<Grant> targetGrants = CharacterRules.LevelGrants(rules, probe, evaluator);
        if (targetGrants.Count > 0)
        {
            List<Definition> availableChoices = [];
            if (options.Features is { Count: > 0 })
            {
                foreach (string featId in options.Features)
                {
                    if (rules.Find(DefinitionTypes.Feature, featId, out string? featErr) is not Definition featDef)
                    {
                        problems.Add(new ModuleDiagnostic("character.reclass", featErr ?? $"Unknown feature '{featId}'."));
                        return null;
                    }

                    availableChoices.Add(featDef);
                }
            }

            probe.Levels[0] = new LevelTaken(newClass, 1, [.. keptFeatures]);
            if (!CharacterRules.ChooseForClassChange(rules, probe, targetGrants, availableChoices, evaluator, problems))
            {
                return null;
            }

            targetLevel1Features.AddRange(probe.Levels[0].Features);
        }
        else
        {
            targetLevel1Features.AddRange(keptFeatures);
        }

        // Compute retained or newly rolled level-1 gain on the level track.
        decimal gain = 0;
        if (rules.LevelTrack is Definition levelTrack)
        {
            if (keepHp && character.Tracks.TryGetValue(levelTrack.Id, out TrackValue? existingTrack) && existingTrack.Max is decimal keptMax)
            {
                gain = Math.Max(1, keptMax);
            }
            else if (rules.TryExpression(newClass, "$.levels[0].hp", out CompiledExpression? hpExpr))
            {
                gain = Math.Max(1, evaluator.Evaluate(hpExpr!, new Scope(probe.ToCreature(), null, ClassLevel: 1, Class: newClass)).Number);
                TrackValue tv = character.Tracks.TryGetValue(levelTrack.Id, out TrackValue? existing)
                    ? existing
                    : (character.Tracks[levelTrack.Id] = new TrackValue());
                tv.Max = gain;
                if (tv.Current is decimal cur && cur > gain)
                {
                    tv.Current = gain;
                }
            }
        }

        // Apply structural mutation, recording the attribute snapshot when level-1 features were chosen
        // so post-hook stat changes (e.g. class_changed attribute caps) keep starting choices reloadable (R12002-15).
        IReadOnlyDictionary<string, decimal>? level1Attributes = targetLevel1Features.Count > 0
            ? new Dictionary<string, decimal>(character.Attributes, StringComparer.Ordinal)
            : null;
        character.Levels.Clear();
        character.Levels.Add(new LevelTaken(newClass, gain, targetLevel1Features) { Attributes = level1Attributes });
        character.LeftClasses.Clear();
        character.UsesFormerClasses = false;
        character.ForfeitsExperience = false;
        if (options.ResetExperience)
        {
            character.Experience = 0;
            character.ClassExperience.Clear();
            if (rules.ExperienceSplit)
            {
                character.ClassExperience[newClass] = 0;
            }
        }
        else if (rules.ExperienceSplit)
        {
            // Keep total XP on the new class and drop former-class keys that have 0 levels so CharacterFile accepts it (R12002-5).
            decimal carriedXp = character.ClassExperience.TryGetValue(previousClass, out decimal prevXp)
                ? prevXp
                : character.Experience;
            character.ClassExperience.Clear();
            character.ClassExperience[newClass] = carriedXp;
        }

        character.Age += ageAdded;

        // Unequip selected items into shared or personal pack using footprint-aware grid placement
        // (overflowing cleanly onto new rows when full so multi-cell items never overlap or get lost; R12020-1).
        List<Definition> unequipped = [];
        Pack destination = sharedPack ?? character.Pack;
        foreach (int index in unequipIndices.OrderByDescending(i => i))
        {
            ItemCopy copy = character.Equipment.CopyAt(index);
            character.Equipment.RemoveAt(index);
            unequipped.Add(copy.Item);
            destination.AddRect(copy, packColumns, packSpaces);
        }

        unequipped.Reverse();

        if (!keepSpells)
        {
            character.Spells.Clear();
            character.Memorised.Clear();
            character.Prepared = null;
        }
        else
        {
            if (character.Spells.Count > 0)
            {
                character.RetainedSpells = true;
            }

            // Keep known spells, but drop memorised/prepared copies that can no longer be budgeted.
            Dictionary<Definition, decimal> budgets = CharacterRules.Budgets(rules, character);
            character.Memorised.RemoveAll(spell => CharacterRules.MemorisedProblem(rules, character, spell, budgets) is not null);
            if (character.Prepared is not null)
            {
                character.Prepared.RemoveAll(spell => !character.Spells.Contains(spell) || !CharacterRules.NeedsPreparing(rules, character, spell));
            }
        }

        return new ReclassResult(previousClass, newClass, previousLevel, ageAdded, character.Age, unequipped, previousExperience);
    }

    /// <summary>Whether the ruleset's <c>advancement.reclass</c> allows retaining former-class spells.</summary>
    internal static bool AllowsRetainedSpells(RuleSet rules)
    {
        return rules.Advancement?.Json.TryGetProperty("reclass", out JsonElement reclass) == true
            && (!reclass.TryGetProperty("keep_spells", out JsonElement keep) || keep.GetBoolean());
    }

    private static void ReverseBoosts(RuleSet rules, Character character, IReadOnlyList<string> boosts)
    {
        foreach (string boosted in boosts.Reverse())
        {
            if (!character.Attributes.TryGetValue(boosted, out decimal after))
            {
                continue;
            }

            decimal min = rules.Stats[boosted].Definition.Json.GetProperty("min").GetDecimal();
            for (decimal score = after - 1; score >= min; score--)
            {
                if (CharacterRules.BoostAmount(rules, score) is decimal amount && score + amount == after)
                {
                    character.Attributes[boosted] = score;
                    break;
                }
            }
        }
    }

    private static void ClampExperienceToCurrentLevels(RuleSet rules, Character character)
    {
        if (rules.AdvancementKind != "experience")
        {
            return;
        }

        if (rules.ExperienceSplit)
        {
            Dictionary<Definition, int> classLevels = character.ClassLevels();
            foreach (Definition cls in character.ClassExperience.Keys.ToList())
            {
                if (!classLevels.TryGetValue(cls, out int lvl))
                {
                    character.ClassExperience.Remove(cls);
                    continue;
                }

                decimal? floor = CharacterRules.ClassLevelExperience(rules, character, cls, Math.Max(1, lvl));
                if (floor is decimal f && character.ClassExperience[cls] > f)
                {
                    character.ClassExperience[cls] = f;
                }
            }

            return;
        }

        if (rules.ExperienceByCharacter && rules.Advancement is not null)
        {
            decimal? floor = CharacterRules.CharacterLevelExperience(rules, character, Math.Max(1, character.Level));
            if (floor is decimal f && character.Experience > f)
            {
                character.Experience = f;
            }

            return;
        }

        if (character.Class is Definition characterClass)
        {
            decimal? floor = CharacterRules.ClassLevelExperience(rules, character, characterClass, Math.Max(1, character.Level));
            if (floor is decimal f && character.Experience > f)
            {
                character.Experience = f;
            }
        }
    }
}
