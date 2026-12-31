using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Characters;

/// <summary>A choice a character makes: <see cref="Count"/> features of any of <see cref="Kinds"/>, and what grants it, for messages.</summary>
public sealed record Grant(IReadOnlyList<string> Kinds, int Count, string From)
{
    public string KindText => string.Join(" or ", Kinds);

    public bool Takes(Definition feature) => Kinds.Contains(feature.Json.GetProperty("kind").GetString()!);
}

/// <summary>A level gained: the character level reached, the class it was taken in, and the hit points it added.</summary>
public sealed record LevelGain(int Level, Definition Class, decimal Amount);

/// <summary>A skill moved by a milestone. IDs are ruleset stat IDs, not display names.</summary>
public sealed record SkillSwap(string From, string To);

/// <summary>The choices supplied when a milestone grants raises, swaps or features.</summary>
public sealed record MilestoneChoices(
    IReadOnlyDictionary<string, decimal>? Raises = null,
    IReadOnlyList<SkillSwap>? Swaps = null,
    IReadOnlyList<string>? Features = null);

/// <summary>The result of one marked-skill improvement check.</summary>
public sealed record SkillImprovement(string Skill, int Marks, decimal Amount, bool Improved);

/// <summary>
/// Advances and validates characters from the rule set's race, class, advancement, equipment, and spell definitions. Problems are rule diagnostics, not exceptions.
/// </summary>
public static partial class CharacterRules
{
    /// <summary>
    /// Checks a character read from a file against what it could have chosen:
    /// replaying its levels, each level's features must fill exactly what
    /// creation (at the first level), the advancement and the class level
    /// granted, meeting each feature's requirements and repeat rule, and its
    /// boosts must number what the advancement granted. Requirements read the
    /// character's current scores.
    /// </summary>
    public static void CheckHistory(RuleSet rules, Character character, List<ModuleDiagnostic> problems)
    {
        Character replay = new() { Name = character.Name, Modules = character.Modules, Race = character.Race };
        replay.LeftClasses.AddRange(character.LeftClasses);
        if (ScoresBeforeBoosts(rules, character, problems) is not Dictionary<string, decimal> scores)
        {
            return;
        }

        foreach ((string id, decimal score) in scores)
        {
            replay.Attributes[id] = score;
        }

        Evaluator evaluator = new(rules, null);
        for (int index = 0; index < character.Levels.Count; index++)
        {
            LevelTaken level = character.Levels[index];
            replay.Levels.Add(new LevelTaken(level.Class, level.Gain, []));
            Dictionary<string, decimal>? savedReplayAttrs = null;
            if (level.Attributes is { Count: > 0 } levelAttrs)
            {
                savedReplayAttrs = new Dictionary<string, decimal>(replay.Attributes, StringComparer.Ordinal);
                replay.Attributes.Clear();
                foreach ((string attrId, decimal attrVal) in levelAttrs)
                {
                    replay.Attributes[attrId] = attrVal;
                }
            }

            List<ModuleDiagnostic> found = [];
            try
            {
                List<Grant> grants = LevelGrants(rules, replay, evaluator);
                List<Definition> choices = [.. level.Features];
                if (Choose(rules, replay, grants, choices, evaluator, found) && NoneLeft(choices, found))
                {
                    int granted = BoostsGranted(rules, replay, evaluator);
                    if (granted != level.Boosts.Count)
                    {
                        found.Add(new ModuleDiagnostic("character.boosts", $"Level {index + 1} grants {granted} boosts, but the file records {level.Boosts.Count}."));
                    }
                }
            }
            catch (RuleFailure failure)
            {
                found.Add(failure.Diagnostic);
            }
            finally
            {
                if (savedReplayAttrs is not null)
                {
                    replay.Attributes.Clear();
                    foreach ((string attrId, decimal attrVal) in savedReplayAttrs)
                    {
                        replay.Attributes[attrId] = attrVal;
                    }
                }
            }

            problems.AddRange(found.Select(problem => problem with { Message = $"Level {index + 1}{(level.Class is Definition taken ? $" ({taken.Name})" : "")}: {problem.Message}" }));
            replay.Levels[^1] = level;
            foreach (string boosted in level.Boosts)
            {
                replay.Attributes[boosted] += BoostAmount(rules, replay.Attributes[boosted]) ?? 0;
            }
        }
    }

    /// <summary>
    /// The character's scores before its level boosts: each boost, last first,
    /// undone by finding the score its amounts table raised to the one after.
    /// </summary>
    private static Dictionary<string, decimal>? ScoresBeforeBoosts(RuleSet rules, Character character, List<ModuleDiagnostic> problems)
    {
        Dictionary<string, decimal> scores = new(character.Attributes);
        foreach ((LevelTaken level, int index) in character.Levels.Select((level, index) => (level, index)).Reverse())
        {
            foreach (string boosted in level.Boosts.Reverse())
            {
                decimal after = scores[boosted];
                if (ScoreBeforeBoost(rules, boosted, after) is not decimal was)
                {
                    problems.Add(new ModuleDiagnostic("character.boosts", $"Level {index + 1}: no boost raises {boosted} to {after}, so the file's scores and boosts don't agree."));
                    return null;
                }

                scores[boosted] = was;
            }
        }

        return scores;
    }

    /// <summary>The attribute score a level boost raised to <paramref name="after"/>, or null when no boost gives that score.</summary>
    internal static decimal? ScoreBeforeBoost(RuleSet rules, string attribute, decimal after)
    {
        decimal min = rules.Stats[attribute].Definition.Json.GetProperty("min").GetDecimal();
        for (decimal score = after - 1; score >= min; score--)
        {
            if (BoostAmount(rules, score) is decimal amount && score + amount == after)
            {
                return score;
            }
        }

        return null;
    }

    /// <summary>What a level boost adds to a score, from the advancement's first level boost table.</summary>
    internal static decimal? BoostAmount(RuleSet rules, decimal score)
    {
        if (rules.Advancement is not Definition advancement || !advancement.Json.TryGetProperty("level_boosts", out JsonElement grants) || grants.GetArrayLength() == 0)
        {
            return null;
        }

        Definition amounts = rules.Reference(advancement, "$.level_boosts[0].amounts");
        return rules.Tables[amounts].Lookup([Value.Of(score)])?.Number;
    }

    /// <summary>How many boosts the advancement grants at the character's latest level.</summary>
    internal static int BoostsGranted(RuleSet rules, Character character, Evaluator evaluator)
    {
        if (rules.Advancement is not Definition advancement || !advancement.Json.TryGetProperty("level_boosts", out JsonElement grants))
        {
            return 0;
        }

        int total = 0;
        for (int index = 0; index < grants.GetArrayLength(); index++)
        {
            if (Holds(rules, evaluator, advancement, $"$.level_boosts[{index}].when", character.ToCreature()))
            {
                total += grants[index].GetProperty("count").GetInt32();
            }
        }

        return total;
    }

    /// <summary>
    /// Why the character may not equip <paramref name="item"/>, or null when it
    /// may: its classes' equipment rules (a class without one allows anything),
    /// any one of them or every one as its race's multiclass_equipment says.
    /// Classes waiting after a class change don't count.
    /// </summary>
    public static string? EquipmentProblem(RuleSet rules, Character character, Definition item)
    {
        return EquipmentProblem(rules, character, ItemCopy.Default(item));
    }

    /// <summary>Why the character may not equip this copy, or null when it may; the rules may read the copy's item.state.</summary>
    public static string? EquipmentProblem(RuleSet rules, Character character, ItemCopy copy, bool checkEquipWhen = true)
    {
        Definition item = copy.Item;
        Creature creature = character.ToCreature();
        Evaluator evaluator = new(rules, null);
        if (checkEquipWhen
            && rules.TryExpression(item, "$.equip_when", out CompiledExpression? itemRule)
            && !evaluator.Evaluate(itemRule!, new Scope(creature, null, Item: copy)).Boolean)
        {
            string reason = item.Json.TryGetProperty("equip_reason", out JsonElement reasonEl) && !string.IsNullOrWhiteSpace(reasonEl.GetString())
                ? reasonEl.GetString()!
                : $"{character.Name} can't equip {item.Name}: requirements not met.";
            return reason;
        }

        List<Definition> refusing = [];
        foreach (Definition characterClass in creature.ClassLevels.Keys)
        {
            if (rules.TryExpression(characterClass, "$.equipment", out CompiledExpression? rule)
                && !evaluator.Evaluate(rule!, new Scope(creature, null, Item: copy)).Boolean)
            {
                refusing.Add(characterClass);
            }
        }

        bool every = character.Race is Definition race && race.Json.TryGetProperty("multiclass_equipment", out JsonElement mode) && mode.GetString() == "all";
        bool refused = every ? refusing.Count > 0 : refusing.Count == creature.ClassLevels.Count && refusing.Count > 0;
        if (!refused)
        {
            return null;
        }

        string classes = string.Join(" and ", refusing.Select(each => each.Name));
        return $"{character.Name} can't equip {item.Name}: {classes} {(refusing.Count == 1 ? "doesn't" : "don't")} allow it.";
    }

    /// <summary>Whether <paramref name="spell"/> is explicitly marked inert (tracked as known without being castable).</summary>
    public static bool IsInertSpell(Definition spell) =>
        spell.Json.TryGetProperty("inert", out JsonElement inertEl) && inertEl.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Why the character can't know <paramref name="spell"/>, or null when it
    /// can: an inert spell is always valid as known; otherwise the spell must be
    /// on one of its classes' lists, castable (it has an effect, field, or
    /// contexts), and payable from its tracks at their maximum.
    /// </summary>
    public static string? SpellProblem(RuleSet rules, Character character, Definition spell)
    {
        if (IsInertSpell(spell))
        {
            return null;
        }

        Creature creature = character.ToCreature();
        bool listed = false;
        if (spell.Json.TryGetProperty("lists", out JsonElement lists))
        {
            foreach (JsonProperty entry in lists.EnumerateObject())
            {
                listed |= creature.ClassLevels.ContainsKey(rules.Reference(spell, $"$.lists.{entry.Name}"));
            }
        }

        if (!listed)
        {
            return $"{spell.Name} isn't on the spell list of any of {character.Name}'s classes.";
        }

        bool hasContexts = spell.Json.TryGetProperty("contexts", out JsonElement ctxEl)
            && ctxEl.ValueKind == JsonValueKind.Array
            && ctxEl.GetArrayLength() > 0;
        if (!spell.Json.TryGetProperty("effect", out _) && !spell.Json.TryGetProperty("field", out _) && !hasContexts)
        {
            return $"{spell.Name} has no combat effect or field effect to cast.";
        }

        Evaluator evaluator = new(rules, null);
        if (spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            foreach (JsonProperty entry in cost.EnumerateObject())
            {
                Definition track = rules.Reference(spell, $"$.cost.{entry.Name}");
                decimal needed = evaluator.Evaluate(rules.Expression(spell, $"$.cost.{entry.Name}"), creature, null).Number;
                decimal max = evaluator.KnownTrackMax(creature, track) ?? 0;
                if (max < needed)
                {
                    return $"{character.Name} can't cast {spell.Name}: it needs {needed} {track.Name.ToLowerInvariant()}, and {character.Name} has at most {max}.";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Whether casting the spell needs a prepared copy: it is on the list of
    /// one of the character's classes that prepares spells, and costs
    /// something (a spell that costs nothing, a cantrip, is always ready).
    /// </summary>
    public static bool NeedsPreparing(RuleSet rules, Character character, Definition spell)
    {
        if (IsInertSpell(spell))
        {
            return false;
        }

        if (!spell.Json.TryGetProperty("lists", out JsonElement lists)
            || !spell.Json.TryGetProperty("cost", out JsonElement cost) || !cost.EnumerateObject().Any())
        {
            return false;
        }

        foreach (JsonProperty entry in lists.EnumerateObject())
        {
            Definition listing = rules.Reference(spell, $"$.lists.{entry.Name}");
            if (character.ClassLevels().ContainsKey(listing) && listing.Json.TryGetProperty("prepares_spells", out JsonElement prepares) && prepares.GetBoolean())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The copies the character prepares each day: its memorised list, or
    /// without one, its known spells that need preparing, taken in order and
    /// round again while its tracks can pay for another.
    /// </summary>
    public static List<Definition> MemorisedPlan(RuleSet rules, Character character)
    {
        if (character.Memorised.Count > 0)
        {
            return character.Memorised.ToList();
        }

        List<Definition> preparing = character.Spells.Where(spell => NeedsPreparing(rules, character, spell)).ToList();
        List<Definition> plan = [];
        Dictionary<Definition, decimal> left = Budgets(rules, character);
        bool added = true;
        for (int pass = 0; added; pass++)
        {
            added = false;
            foreach (Definition spell in preparing)
            {
                // A spell that costs nothing is prepared once, or the passes would never end.
                bool free = !spell.Json.TryGetProperty("cost", out JsonElement cost) || !cost.EnumerateObject().Any();
                if ((pass == 0 || !free) && Pay(rules, character, spell, left))
                {
                    plan.Add(spell);
                    added |= !free;
                }
            }
        }

        return plan;
    }

    /// <summary>The prepared copies the character has left to cast.</summary>
    public static List<Definition> PreparedLeft(RuleSet rules, Character character) => character.Prepared?.ToList() ?? MemorisedPlan(rules, character);

    /// <summary>
    /// Sets the copies the character memorises each day, in order, and
    /// prepares them now: each a spell it knows that needs preparing, all of
    /// them together payable from its tracks at their maximum.
    /// </summary>
    /// <param name="prepareNow">False during an adventure: the copies left stay as they are, and the new list is prepared at the next rest that prepares spells.</param>
    public static bool SetMemorised(RuleSet rules, Character character, IReadOnlyList<string> ids, List<ModuleDiagnostic> problems, bool prepareNow = true)
    {
        int before = problems.Count;
        List<Definition> plan = [];
        Dictionary<Definition, decimal> left = Budgets(rules, character);
        foreach (string id in ids)
        {
            if (Find(rules, DefinitionTypes.Spell, id, "spell", problems) is not Definition spell)
            {
                continue;
            }

            if (MemorisedProblem(rules, character, spell, left) is string problem)
            {
                problems.Add(new ModuleDiagnostic("character.spell", problem, spell.Module, spell.File, "$"));
                continue;
            }

            plan.Add(spell);
        }

        if (problems.Count > before)
        {
            return false;
        }

        List<Definition> unspent = PreparedLeft(rules, character);
        character.Memorised.Clear();
        character.Memorised.AddRange(plan);
        character.Prepared = prepareNow ? null : unspent;
        return true;
    }

    /// <summary>Why the character can't memorise another copy of the spell with what <paramref name="left"/> of its tracks remains, or null (and pays for it) when it can.</summary>
    public static string? MemorisedProblem(RuleSet rules, Character character, Definition spell, Dictionary<Definition, decimal> left)
    {
        if (IsInertSpell(spell))
        {
            return $"{spell.Name} is inert and cannot be memorised.";
        }

        if (!character.Spells.Contains(spell))
        {
            return $"{character.Name} doesn't know {spell.Name}; it can memorise only spells it knows.";
        }

        if (!NeedsPreparing(rules, character, spell))
        {
            return $"{spell.Name} isn't prepared: none of {character.Name}'s classes that have it on their list prepares spells.";
        }

        return Pay(rules, character, spell, left) ? null : $"{character.Name} can't memorise another {spell.Name}: its tracks can't pay for every copy.";
    }

    /// <summary>The character's tracks at their maximum, for paying a day's prepared spells from.</summary>
    public static Dictionary<Definition, decimal> Budgets(RuleSet rules, Character character)
    {
        Creature creature = character.ToCreature();
        Evaluator evaluator = new(rules, null);
        return rules.Tracks.Values.ToDictionary(track => track, track => evaluator.KnownTrackMax(creature, track) ?? 0);
    }

    /// <summary>Takes the spell's cost from <paramref name="left"/> when all of it is there; returns whether it was.</summary>
    private static bool Pay(RuleSet rules, Character character, Definition spell, Dictionary<Definition, decimal> left)
    {
        if (!spell.Json.TryGetProperty("cost", out JsonElement cost))
        {
            return true;
        }

        Creature creature = character.ToCreature();
        Evaluator evaluator = new(rules, null);
        Dictionary<Definition, decimal> costs = cost.EnumerateObject().ToDictionary(
            entry => rules.Reference(spell, $"$.cost.{entry.Name}"),
            entry => evaluator.Evaluate(rules.Expression(spell, $"$.cost.{entry.Name}"), creature, null).Number);
        if (costs.Any(entry => left[entry.Key] < entry.Value))
        {
            return false;
        }

        foreach ((Definition track, decimal amount) in costs)
        {
            left[track] -= amount;
        }

        return true;
    }

    /// <summary>The spells the character could know, in the module set's order: those <see cref="SpellProblem"/> has nothing against.</summary>
    public static List<Definition> CastableSpells(RuleSet rules, Character character)
    {
        return rules.OfType(DefinitionTypes.Spell).Where(spell => SpellProblem(rules, character, spell) is null).ToList();
    }

    /// <summary>Gives the character these spells to know, in order; problems name each one it can't.</summary>
    public static bool SetSpells(RuleSet rules, Character character, IReadOnlyList<string> ids, List<ModuleDiagnostic> problems)
    {
        int before = problems.Count;
        List<Definition> spells = [];
        foreach (string id in ids)
        {
            if (Find(rules, DefinitionTypes.Spell, id, "spell", problems) is not Definition spell)
            {
                continue;
            }

            if (SpellProblem(rules, character, spell) is string problem)
            {
                problems.Add(new ModuleDiagnostic("character.spell", problem, spell.Module, spell.File, "$.lists"));
            }
            else if (!spells.Contains(spell))
            {
                spells.Add(spell);
            }
        }

        if (problems.Count > before)
        {
            return false;
        }

        character.Spells.Clear();
        character.Spells.AddRange(spells);
        // Copies of spells it no longer knows are forgotten; the rest are prepared afresh.
        character.Memorised.RemoveAll(spell => !spells.Contains(spell));
        character.Prepared = null;
        return true;
    }

    /// <summary>Gives the character these items in order; problems name each one it cannot equip.</summary>
    public static bool SetEquipment(RuleSet rules, Character character, IReadOnlyList<string> ids, List<ModuleDiagnostic> problems)
    {
        int before = problems.Count;
        List<Definition> equipment = [];
        foreach (string id in ids)
        {
            if (Find(rules, DefinitionTypes.Item, id, "equipment", problems) is not Definition item)
            {
                continue;
            }

            if (EquipmentProblem(rules, character, item) is string problem)
            {
                problems.Add(new ModuleDiagnostic("character.equipment", problem, item.Module, item.File, "$.equipment"));
            }
            else
            {
                equipment.Add(item);
            }
        }

        if (problems.Count > before)
        {
            return false;
        }

        character.Equipment.Clear();
        character.Equipment.AddRange(equipment);
        return true;
    }

    /// <summary>
    /// The choices a new character's first level in <paramref name="characterClass"/>
    /// grants besides creation's: the advancement's grants whose "when" holds
    /// for a first-level creature of the class, then the class's first level.
    /// A "when" that needs more than that (such as an attribute) is left out.
    /// </summary>
    public static List<Grant> FirstLevelChoices(RuleSet rules, Definition characterClass)
    {
        Creature probe = new("self") { Class = characterClass, Level = 1, AdvancingClasses = 1 };
        probe.ClassLevels[characterClass] = 1;
        Evaluator evaluator = new(rules, null);
        List<Grant> grants = [];
        if (rules.Advancement is Definition advancement && advancement.Json.TryGetProperty("grants", out JsonElement advancementGrants))
        {
            for (int index = 0; index < advancementGrants.GetArrayLength(); index++)
            {
                try
                {
                    if (evaluator.Evaluate(rules.Expression(advancement, $"$.grants[{index}].when"), probe, null).Boolean)
                    {
                        grants.Add(Grant(advancementGrants[index], $"level 1 ({advancement.QualifiedId})"));
                    }
                }
                catch (ExpressionException)
                {
                }
            }
        }

        grants.AddRange(Grants(characterClass.Json.GetProperty("levels")[0], "grants", $"{characterClass.Name} level 1"));
        return grants;
    }

    /// <summary>Gives a character a portrait asset; problems name the reference.</summary>
    public static bool SetPortrait(RuleSet rules, Character character, string reference, List<ModuleDiagnostic> problems)
    {
        if (FindPortrait(rules, reference, problems) is not Definition portrait)
        {
            return false;
        }

        character.Portrait = portrait;
        return true;
    }

    /// <summary>The portrait asset <paramref name="reference"/> names, or null with the problem.</summary>
    public static Definition? FindPortrait(RuleSet rules, string reference, List<ModuleDiagnostic> problems)
    {
        if (rules.Find(DefinitionTypes.Asset, reference, out string? missing) is not Definition asset)
        {
            problems.Add(new ModuleDiagnostic("character.portrait", missing!));
            return null;
        }

        if (PortraitProblem(asset) is string problem)
        {
            problems.Add(new ModuleDiagnostic("character.portrait", problem));
            return null;
        }

        return asset;
    }

    /// <summary>Why an asset can't be a portrait (a picture slot), or null when it can.</summary>
    public static string? PortraitProblem(Definition asset) => Media.Problem("picture", asset);

    /// <summary>What a campaign's hooks do as a level is taken.</summary>
    /// <param name="Gained">Told of each level once it is taken.</param>
    /// <param name="Before">Runs before a level's hit points are worked out.</param>
    /// <param name="LevelHp">Gives a level's hit points in place of the class's roll, or null to leave them to it.</param>
    /// <param name="BeginRollback">Remembers what the hooks may change, and returns what puts it back when the level can't be taken.</param>
    public sealed record LevelHooks(
        Action<LevelGain>? Gained = null,
        Action<BeforeLevelUp>? Before = null,
        Func<LevelHpRequest, LevelHp?>? LevelHp = null,
        Func<Action>? BeginRollback = null);

    /// <summary>
    /// Adds experience and gains every level it reaches, rolling hit points
    /// for each. Under an advancement by character, each level is taken in
    /// <paramref name="nextClass"/> (a new class must accept the character),
    /// otherwise in the class of the latest level; with experience by class
    /// the character stays in its class. Levelling stops where that class has
    /// no more levels. The choices each level grants take <paramref name="features"/>
    /// by kind, in order. On a problem it returns null and the character may
    /// be partly advanced; don't save it.
    /// </summary>
    /// <summary>Context passed to a pre-level-up callback immediately before a level's HP expression is evaluated.</summary>
    public sealed record BeforeLevelUp(Definition Class, int CurrentLevel, int NextLevel, int CurrentClassLevel, int NextClassLevel);

    /// <summary>Context passed to an optional per-level HP resolver right after pre-level-up callbacks and before the class HP expression runs.</summary>
    public sealed record LevelHpRequest(Definition Class, int Level, int ClassLevel);

    /// <summary>The hit points a hook gives for a level in place of the class's roll; <see cref="Failed"/> when it took the question and failed, so the level isn't taken.</summary>
    public sealed record LevelHp(decimal Kept)
    {
        public static LevelHp Failed { get; } = new(0);
    }

    public static List<LevelGain>? AddExperience(
        RuleSet rules,
        Character character,
        decimal experience,
        DiceRoller dice,
        List<ModuleDiagnostic> problems,
        string? nextClass = null,
        IReadOnlyList<string>? features = null,
        IReadOnlyList<string>? boosts = null,
        bool trained = false,
        bool oneLevel = false,
        LevelHooks? hooks = null)
    {
        if (rules.AdvancementKind != "experience")
        {
            string kind = rules.AdvancementKind;
            string owner = rules.Advancement?.QualifiedId ?? "this ruleset";
            problems.Add(new ModuleDiagnostic(
                "character.experience",
                $"{owner} selects '{kind}' advancement, which has no experience levels; character level cannot add experience or take a level."));
            return null;
        }

        if (RequiresTraining(rules) && !trained)
        {
            problems.Add(new ModuleDiagnostic("character.training", "This ruleset requires paid training before a level; earn experience in play and use train <member> at a training event."));
            return null;
        }

        // Without hooks (or before any has fired), an error rolls back the entire pass
        // atomically. Once a hook has heard of a committed level, each subsequent level is snapshotted individually inside
        // Advance so a failed later level rolls back only itself without discarding
        // already-committed levels or duplicating script side effects (R12002-3 / R12002-11).
        LevelSnapshot before = LevelSnapshot.Of(character);
        List<LevelGain>? gains = Gain(rules, character, experience, dice, problems, nextClass, features, boosts, oneLevel, hooks);
        if (gains is null)
        {
            before.Restore(character);
        }

        return gains;
    }

    /// <summary>
    /// Adds experience earned in play. Levels it reaches are taken at once when
    /// they need no choice; otherwise they wait (<see cref="ReadyToLevel"/>)
    /// for <see cref="AddExperience"/> with no more experience and the choices.
    /// Where each level's class is chosen (experience by character), every
    /// level waits.
    /// </summary>
    public static bool RequiresTraining(RuleSet rules) => rules.Advancement?.Json.TryGetProperty("training", out _) == true;

    /// <summary>True when earned experience accumulates until an explicit level / advance_levels pass (without requiring paid training).</summary>
    public static bool DefersLevelUp(RuleSet rules) =>
        rules.Advancement is Definition advancement
        && advancement.Json.TryGetProperty("defer_level_up", out JsonElement defer)
        && defer.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Maximum level allowed for <paramref name="characterClass"/>, or null when formula continuation is unbounded.
    /// When <paramref name="character"/> is supplied, dynamic <c>max_level</c> expressions on the class and advancement
    /// are also evaluated against that character; without a character, only fixed integer caps apply so imported
    /// characters already above a dynamic cap remain valid.
    /// </summary>
    public static int? ClassMaxLevel(RuleSet rules, Definition characterClass, Character? character = null)
    {
        int tableLen = characterClass.Json.GetProperty("levels").GetArrayLength();
        bool hasFormula = rules.ExperienceByCharacter
            ? rules.Advancement?.Json.TryGetProperty("xp_formula", out _) == true
            : characterClass.Json.TryGetProperty("xp_formula", out _);
        int? currentClassLevel = character is not null ? character.ClassLevels().GetValueOrDefault(characterClass) : null;
        int? classCap = EvaluateMaxLevel(rules, characterClass, character, characterClass, currentClassLevel);
        int? advCap = rules.Advancement is Definition adv
            ? EvaluateMaxLevel(rules, adv, character, characterClass, currentClassLevel)
            : null;

        if (!hasFormula)
        {
            int cap = tableLen;
            if (classCap is int cc)
            {
                cap = Math.Min(cap, cc);
            }

            if (advCap is int ac)
            {
                cap = Math.Min(cap, ac);
            }

            return cap;
        }

        if (classCap is int cCap && advCap is int aCap)
        {
            return Math.Min(cCap, aCap);
        }

        return classCap ?? advCap;
    }

    private static int? EvaluateMaxLevel(RuleSet rules, Definition owner, Character? character, Definition? characterClass, int? classLevel)
    {
        if (!owner.Json.TryGetProperty("max_level", out JsonElement maxEl))
        {
            return null;
        }

        if (maxEl.ValueKind == JsonValueKind.Number && maxEl.TryGetInt32(out int fixedCap))
        {
            return fixedCap;
        }

        if (character is not null
            && maxEl.ValueKind == JsonValueKind.String
            && rules.TryExpression(owner, "$.max_level", out CompiledExpression? expr))
        {
            Evaluator evaluator = new(rules, null);
            Creature creature = character.ToCreature();
            Scope scope = new(
                creature,
                null,
                ClassLevel: classLevel ?? character.Level,
                Class: characterClass ?? character.LatestClass ?? character.Class);
            return (int)decimal.Floor(evaluator.Evaluate(expr!, scope).Number);
        }

        return null;
    }

    /// <summary>Cumulative experience required for total character level <paramref name="targetLevel"/> (1-based) under experience "character".</summary>
    public static decimal? CharacterLevelExperience(RuleSet rules, Character character, int targetLevel, Definition? forClass = null, bool enforceCap = true)
    {
        if (targetLevel < 1 || rules.Advancement is not Definition advancement || !advancement.Json.TryGetProperty("levels", out JsonElement levels))
        {
            return null;
        }

        Definition? capClass = forClass ?? character.LatestClass ?? character.Class;
        if (enforceCap && EvaluateMaxLevel(rules, advancement, character, capClass, character.Level) is int cap && targetLevel > cap)
        {
            return null;
        }

        int tableLen = levels.GetArrayLength();
        if (targetLevel <= tableLen)
        {
            return levels[targetLevel - 1].GetDecimal();
        }

        if (!rules.TryExpression(advancement, "$.xp_formula", out CompiledExpression? formula))
        {
            return null;
        }

        Evaluator evaluator = new(rules, null);
        Creature creature = character.ToCreature();
        Definition? formulaClass = character.LatestClass;
        decimal threshold = evaluator.Evaluate(formula!, new Scope(creature, null, ClassLevel: targetLevel, Class: formulaClass)).Number;
        if (targetLevel > 1)
        {
            decimal prev = targetLevel - 1 <= tableLen
                ? levels[targetLevel - 2].GetDecimal()
                : evaluator.Evaluate(formula!, new Scope(creature, null, ClassLevel: targetLevel - 1, Class: formulaClass)).Number;
            if (threshold <= prev)
            {
                return null;
            }
        }

        return threshold;
    }

    /// <summary>Cumulative experience required for class level <paramref name="targetLevel"/> (1-based) in <paramref name="characterClass"/>.</summary>
    public static decimal? ClassLevelExperience(RuleSet rules, Character character, Definition characterClass, int targetLevel, bool enforceCap = true)
    {
        if (targetLevel < 1)
        {
            return null;
        }

        if (enforceCap && ClassMaxLevel(rules, characterClass, character) is int cap && targetLevel > cap)
        {
            return null;
        }

        JsonElement levels = characterClass.Json.GetProperty("levels");
        int tableLen = levels.GetArrayLength();
        if (targetLevel <= tableLen)
        {
            return levels[targetLevel - 1].TryGetProperty("xp", out JsonElement xpEl) ? xpEl.GetDecimal() : null;
        }

        if (!rules.TryExpression(characterClass, "$.xp_formula", out CompiledExpression? formula))
        {
            return null;
        }

        Evaluator evaluator = new(rules, null);
        Creature creature = character.ToCreature();
        decimal threshold = evaluator.Evaluate(formula!, new Scope(creature, null, ClassLevel: targetLevel, Class: characterClass)).Number;
        if (targetLevel > 1)
        {
            decimal? prev = targetLevel - 1 <= tableLen
                ? (levels[targetLevel - 2].TryGetProperty("xp", out JsonElement prevXp) ? prevXp.GetDecimal() : null)
                : evaluator.Evaluate(formula!, new Scope(creature, null, ClassLevel: targetLevel - 1, Class: characterClass)).Number;
            if (prev is decimal previous && threshold <= previous)
            {
                return null;
            }
        }

        return threshold;
    }

    /// <summary>True when this ruleset uses immediate practice-by-doing improvement checks.</summary>
    public static bool IsImmediateImprovement(RuleSet rules) =>
        rules.Advancement is Definition advancement
        && advancement.Json.TryGetProperty("improvement", out JsonElement improvement)
        && improvement.TryGetProperty("immediate", out JsonElement immediate)
        && immediate.GetBoolean();

    /// <summary>True when failed skill uses also practice the skill under improvement advancement.</summary>
    public static bool ImprovesOnFailure(RuleSet rules) =>
        rules.Advancement is Definition advancement
        && advancement.Json.TryGetProperty("improvement", out JsonElement improvement)
        && improvement.TryGetProperty("on_failure", out JsonElement onFailure)
        && onFailure.GetBoolean();

    /// <summary>
    /// Records one skill use under improvement advancement. When
    /// <c>advancement.improvement.immediate</c> is true, evaluates and applies
    /// the improvement check right away and returns the result; otherwise
    /// records a deferred experience mark (<see cref="MarkSkillUse"/>) and
    /// returns null.
    /// </summary>
    public static SkillImprovement? PracticeSkill(
        RuleSet rules,
        Character character,
        string skill,
        bool succeeded,
        DiceRoller dice,
        List<ModuleDiagnostic> problems)
    {
        if (rules.Advancement is not Definition advancement
            || !advancement.Json.TryGetProperty("improvement", out _))
        {
            return null;
        }

        if (!succeeded && !ImprovesOnFailure(rules))
        {
            return null;
        }

        if (!rules.Stats.ContainsKey(skill) || ImprovementCheck(rules, skill) is null)
        {
            return null;
        }

        if (!IsImmediateImprovement(rules))
        {
            MarkSkillUse(rules, character, skill, problems);
            return null;
        }

        Evaluator evaluator = new(rules, dice);
        return EvaluateSingleImprovement(rules, advancement, character, skill, marks: 1, evaluator, problems);
    }

    /// <summary>
    /// Records one successful use of a skill for an improvement advancement.
    /// Combat checks call this through the character attached to their party
    /// combatant; a ruleset without improvement advancement simply has no mark
    /// to record.
    /// </summary>
    public static bool MarkSkillUse(RuleSet rules, Character character, string skill, List<ModuleDiagnostic> problems)
    {
        if (rules.Advancement is not Definition advancement
            || !advancement.Json.TryGetProperty("improvement", out _))
        {
            problems.Add(new ModuleDiagnostic("character.improvement", "This ruleset does not configure improvement checks."));
            return false;
        }

        if (!rules.Stats.ContainsKey(skill))
        {
            problems.Add(new ModuleDiagnostic("character.improvement", $"'{skill}' is not a stat in this ruleset; a successful check can only mark a declared skill."));
            return false;
        }

        if (ImprovementCheck(rules, skill) is null)
        {
            problems.Add(new ModuleDiagnostic("character.improvement", $"The advancement has no improvement check for skill '{skill}'; add it to advancement.improvement.checks or remove the check's skill."));
            return false;
        }

        // BRP grants one experience check per skill per adventure; repeated
        // successful uses keep that check rather than creating a queue of
        // identical rolls.
        character.SkillMarks[skill] = 1;
        return true;
    }

    /// <summary>
    /// Runs the ruleset-selected improvement check for every marked skill. A
    /// mark is consumed after a successful or failed check; a malformed
    /// expression leaves it in place so a caller can report and fix the
    /// authored rule without silently losing progress.
    /// </summary>
    public static List<SkillImprovement> ImproveMarkedSkills(RuleSet rules, Character character, DiceRoller dice, List<ModuleDiagnostic> problems)
    {
        List<SkillImprovement> results = [];
        if (rules.Advancement is not Definition advancement || !advancement.Json.TryGetProperty("improvement", out _))
        {
            problems.Add(new ModuleDiagnostic("character.improvement", "The improvement advancement has no improvement rules."));
            return results;
        }

        Evaluator evaluator = new(rules, dice);
        foreach ((string skill, int marks) in character.SkillMarks.ToList())
        {
            if (marks <= 0)
            {
                character.SkillMarks.Remove(skill);
                continue;
            }

            if (EvaluateSingleImprovement(rules, advancement, character, skill, marks, evaluator, problems) is SkillImprovement result)
            {
                character.SkillMarks.Remove(skill);
                results.Add(result);
            }
        }

        return results;
    }

    private static SkillImprovement? EvaluateSingleImprovement(
        RuleSet rules,
        Definition advancement,
        Character character,
        string skill,
        int marks,
        Evaluator evaluator,
        List<ModuleDiagnostic> problems)
    {
        if (ImprovementCheck(rules, skill) is not (JsonElement check, string path))
        {
            problems.Add(new ModuleDiagnostic("character.improvement", $"The advancement has no improvement check for marked skill '{skill}'.", advancement.Module, advancement.File, "$.improvement.checks"));
            return null;
        }

        try
        {
            Creature creature = character.ToCreature();
            decimal? headroom = null;
            if (check.TryGetProperty("max", out _))
            {
                decimal ceiling = EvaluateValue(rules, evaluator, advancement, $"{path}.max", creature).Number;
                decimal current = evaluator.Stat(creature, skill).Number;
                headroom = ceiling - current;
                if (headroom <= 0)
                {
                    return new SkillImprovement(skill, marks, 0, false);
                }
            }

            bool improved = EvaluateValue(rules, evaluator, advancement, $"{path}.when", creature).Boolean;
            decimal amount = improved ? EvaluateValue(rules, evaluator, advancement, $"{path}.amount", creature).Number : 0;
            if (improved && amount <= 0)
            {
                problems.Add(new ModuleDiagnostic("character.improvement", $"Improvement check for {skill} succeeded with an empty gain ({amount}); amount must be greater than 0.", advancement.Module, advancement.File, $"{path}.amount"));
                return null;
            }

            if (improved && headroom is decimal maxGain)
            {
                amount = Math.Min(amount, maxGain);
                if (amount <= 0)
                {
                    improved = false;
                }
            }

            if (improved)
            {
                character.StatBonuses[skill] = checked(character.StatBonuses.GetValueOrDefault(skill) + amount);
            }

            return new SkillImprovement(skill, marks, amount, improved);
        }
        catch (RuleFailure failure)
        {
            problems.Add(failure.Diagnostic);
            return null;
        }
    }

    /// <summary>Applies a ruleset milestone choice, atomically when every choice is valid.</summary>
    public static bool ApplyMilestone(RuleSet rules, Character character, MilestoneChoices choices, List<ModuleDiagnostic> problems)
    {
        if (rules.AdvancementKind != "milestone")
        {
            problems.Add(new ModuleDiagnostic("character.milestone", "This ruleset does not select milestone advancement."));
            return false;
        }

        if (rules.Advancement is not Definition advancement || !advancement.Json.TryGetProperty("milestones", out JsonElement config))
        {
            problems.Add(new ModuleDiagnostic("character.milestone", "The milestone advancement has no milestone choices."));
            return false;
        }

        int before = problems.Count;
        Dictionary<string, decimal> attributes = new(character.Attributes);
        Dictionary<string, decimal> bonuses = new(character.StatBonuses);
        List<Definition> features = [.. character.MilestoneFeatures];
        Dictionary<string, decimal> raises = choices.Raises is IReadOnlyDictionary<string, decimal> givenRaises ? new(givenRaises) : [];
        List<SkillSwap> swaps = [.. choices.Swaps ?? []];
        List<string> featureChoices = [.. choices.Features ?? []];

        int raiseCount = config.TryGetProperty("skill_raise", out JsonElement raiseConfig) ? raiseConfig.GetProperty("count").GetInt32() : 0;
        decimal raiseAmount = config.TryGetProperty("skill_raise", out _) ? raiseConfig.GetProperty("amount").GetDecimal() : 0;
        int swapCount = config.TryGetProperty("skill_swap", out JsonElement swapConfig) ? swapConfig.GetProperty("count").GetInt32() : 0;
        int featureCount = config.TryGetProperty("feature", out JsonElement featureConfig) ? featureConfig.GetProperty("count").GetInt32() : 0;
        string featureKind = config.TryGetProperty("feature", out _) ? featureConfig.GetProperty("kind").GetString()! : "";

        if (raises.Count > raiseCount)
        {
            problems.Add(new ModuleDiagnostic("character.milestone", $"This milestone allows {raiseCount} skill raise(s), but {raises.Count} were chosen.", advancement.Module, advancement.File, "$.milestones.skill_raise"));
        }

        Evaluator evaluator = new(rules, null);
        Creature currentCreature = character.ToCreature();
        Dictionary<string, decimal> current = [];
        foreach (string skill in raises.Keys.Concat(swaps.SelectMany(swap => new[] { swap.From, swap.To })).Distinct())
        {
            if (!rules.Stats.ContainsKey(skill))
            {
                problems.Add(new ModuleDiagnostic("character.milestone", $"'{skill}' is not a stat in this ruleset; choose a declared skill."));
                continue;
            }

            try
            {
                current[skill] = evaluator.Stat(currentCreature, skill).Number;
            }
            catch (ExpressionException exception)
            {
                problems.Add(new ModuleDiagnostic("character.milestone", $"Can't read {skill} for {character.Name}: {exception.Message}"));
            }
        }

        HashSet<string> touched = [];
        foreach ((string skill, decimal amount) in raises)
        {
            if (!touched.Add(skill))
            {
                problems.Add(new ModuleDiagnostic("character.milestone", $"Milestone choices use {skill} more than once."));
            }
            if (amount != raiseAmount)
            {
                problems.Add(new ModuleDiagnostic("character.milestone", $"Milestone raises must use amount {raiseAmount}, but {skill} was given {amount}.", advancement.Module, advancement.File, "$.milestones.skill_raise.amount"));
            }
            if (!current.TryGetValue(skill, out decimal score))
            {
                continue;
            }
            if (rules.Stats[skill].IsAttribute && rules.Stats[skill].Definition.Json.TryGetProperty("max", out JsonElement max) && score + amount > max.GetDecimal())
            {
                problems.Add(new ModuleDiagnostic("character.milestone", $"Raising {skill} would exceed its maximum {max.GetDecimal()}.", rules.Stats[skill].Definition.Module, rules.Stats[skill].Definition.File, "$.max"));
            }
        }

        if (swaps.Count > swapCount)
        {
            problems.Add(new ModuleDiagnostic("character.milestone", $"This milestone allows {swapCount} skill swap(s), but {swaps.Count} were chosen.", advancement.Module, advancement.File, "$.milestones.skill_swap"));
        }

        Dictionary<string, decimal> desired = [];
        foreach (SkillSwap swap in swaps)
        {
            if (!touched.Add(swap.From) || !touched.Add(swap.To) || swap.From == swap.To)
            {
                problems.Add(new ModuleDiagnostic("character.milestone", $"Milestone swap {swap.From}={swap.To} must name two skills not used by another choice."));
                continue;
            }
            if (current.ContainsKey(swap.From) && current.ContainsKey(swap.To))
            {
                desired[swap.From] = current[swap.To];
                desired[swap.To] = current[swap.From];
            }
        }

        if (featureChoices.Count > featureCount)
        {
            problems.Add(new ModuleDiagnostic("character.milestone", $"This milestone allows {featureCount} {featureKind} feature(s), but {featureChoices.Count} were chosen.", advancement.Module, advancement.File, "$.milestones.feature"));
        }

        List<Definition> chosenFeatures = [];
        foreach (string reference in featureChoices)
        {
            if (Find(rules, DefinitionTypes.Feature, reference, "feature", problems) is not Definition feature)
            {
                continue;
            }
            if (feature.Json.GetProperty("kind").GetString() != featureKind)
            {
                problems.Add(new ModuleDiagnostic("character.milestone", $"{feature.QualifiedId} is a {feature.Json.GetProperty("kind").GetString()} feature, but this milestone grants {featureKind}."));
                continue;
            }
            if (Problem(rules, character, feature, evaluator) is ModuleDiagnostic problem)
            {
                problems.Add(problem);
                continue;
            }
            chosenFeatures.Add(feature);
        }

        if (problems.Count == before)
        {
            foreach ((string skill, decimal amount) in raises)
            {
                AddStatBonus(rules, character, skill, amount);
            }
            foreach ((string skill, decimal value) in desired)
            {
                SetStatValue(rules, character, skill, value);
            }
            character.MilestoneFeatures.AddRange(chosenFeatures);
            return true;
        }

        character.Attributes.Clear();
        foreach ((string id, decimal score) in attributes)
        {
            character.Attributes[id] = score;
        }
        character.StatBonuses.Clear();
        foreach ((string id, decimal bonus) in bonuses)
        {
            character.StatBonuses[id] = bonus;
        }
        character.MilestoneFeatures.Clear();
        character.MilestoneFeatures.AddRange(features);
        return false;
    }

    public static List<LevelGain> Award(
        RuleSet rules,
        Character character,
        decimal experience,
        DiceRoller dice,
        LevelHooks? hooks = null)
    {
        if (character.ForfeitsExperience)
        {
            return [];
        }

        bool classChosen = rules.ExperienceByCharacter;
        if (rules.AdvancementKind == "experience"
            && !RequiresTraining(rules)
            && !DefersLevelUp(rules)
            && !classChosen
            && AddExperience(rules, character, experience, dice, [], hooks: hooks) is List<LevelGain> gains)
        {
            return gains;
        }

        Earn(rules, character, experience);
        return [];
    }

    /// <summary>Adds experience without taking the levels it reaches.</summary>
    internal static void Earn(RuleSet rules, Character character, decimal experience)
    {
        character.Experience = checked(character.Experience + experience);
        if (rules.ExperienceSplit)
        {
            Share(character, experience);
        }
    }

    /// <summary>
    /// Calls on the character's dormant classes or stops: while it does, their
    /// abilities work as if it had never left them, and it earns no experience
    /// for the rest of the adventure (stopping doesn't give it back).
    /// </summary>
    public static bool UseFormerClasses(RuleSet rules, Character character, bool use, List<ModuleDiagnostic> problems)
    {
        if (use && !character.HasDormantClasses())
        {
            problems.Add(new ModuleDiagnostic("character.class", $"{character.Name} has no class waiting for its new class to pass it, so there is nothing to call on."));
            return false;
        }

        bool was = character.UsesFormerClasses;
        character.UsesFormerClasses = use;
        List<Definition> refused = character.Equipment.Where(item => EquipmentProblem(rules, character, item) is not null).ToList();
        if (refused.Count > 0)
        {
            character.UsesFormerClasses = was;
            problems.Add(new ModuleDiagnostic("character.class", $"{character.Name} holds {string.Join(", ", refused.Select(item => item.Name))}, which only a former class allows; put it away first."));
            return false;
        }

        character.ForfeitsExperience |= use;
        return true;
    }

    /// <summary>Whether the character has the experience for a level it hasn't taken.</summary>
    public static bool ReadyToLevel(RuleSet rules, Character character, Definition? forClass = null)
    {
        if (rules.ExperienceSplit)
        {
            return character.ClassProgress(rules).Any(progress => progress.Next is decimal needed && progress.Experience >= needed);
        }

        return character.NextLevelExperience(rules, forClass) is decimal next && character.Experience >= next;
    }

    /// <summary>With experience split, divides experience evenly (rounding down) between the classes the character advances in.</summary>
    private static void Share(Character character, decimal experience)
    {
        List<Definition> advancing = character.AdvancingClasses();
        if (advancing.Count == 0)
        {
            return;
        }

        decimal share = decimal.Floor(experience / advancing.Count);
        foreach (Definition each in advancing)
        {
            character.ClassExperience[each] = checked(character.ClassExperience.GetValueOrDefault(each) + share);
        }
    }

    /// <summary>What levelling changes, kept so a level that can't be taken can be undone.</summary>
    private sealed record LevelSnapshot(
        List<LevelTaken> Levels,
        Dictionary<Definition, decimal> ClassExperience,
        List<Definition> LeftClasses,
        decimal Experience,
        int SkillPoints,
        Dictionary<string, decimal> Attributes,
        Dictionary<string, decimal> StatBonuses,
        Dictionary<string, (decimal? Current, decimal? Max)> Tracks)
    {
        public static LevelSnapshot Of(Character character)
        {
            return new LevelSnapshot(
                [.. character.Levels],
                new(character.ClassExperience),
                [.. character.LeftClasses],
                character.Experience,
                character.SkillPoints,
                new(character.Attributes),
                new(character.StatBonuses),
                character.Tracks.ToDictionary(entry => entry.Key, entry => (entry.Value.Current, entry.Value.Max)));
        }

        public void Restore(Character character)
        {
            character.Levels.Clear();
            character.Levels.AddRange(Levels);
            character.ClassExperience.Clear();
            foreach ((Definition each, decimal experience) in ClassExperience)
            {
                character.ClassExperience[each] = experience;
            }

            character.LeftClasses.Clear();
            character.LeftClasses.AddRange(LeftClasses);
            character.Experience = Experience;
            character.SkillPoints = SkillPoints;
            character.Attributes.Clear();
            foreach ((string id, decimal score) in Attributes)
            {
                character.Attributes[id] = score;
            }

            character.StatBonuses.Clear();
            foreach ((string id, decimal bonus) in StatBonuses)
            {
                character.StatBonuses[id] = bonus;
            }

            character.Tracks.Clear();
            foreach ((string id, (decimal? current, decimal? max)) in Tracks)
            {
                character.Tracks[id] = new TrackValue { Current = current, Max = max };
            }
        }
    }

    private static List<LevelGain>? Gain(
        RuleSet rules,
        Character character,
        decimal experience,
        DiceRoller dice,
        List<ModuleDiagnostic> problems,
        string? nextClass,
        IReadOnlyList<string>? features,
        IReadOnlyList<string>? boosts,
        bool oneLevel,
        LevelHooks? hooks = null)
    {
        bool hasHooks = hooks is not null;
        Queue<string> boostChoices = new(boosts ?? []);
        List<Definition>? choices = FindFeatures(rules, features, problems);
        if (choices is null)
        {
            return null;
        }

        Definition? chosen = null;
        if (nextClass is not null)
        {
            chosen = Find(rules, DefinitionTypes.Class, nextClass, "class", problems);
            if (chosen is null || !CanTake(rules, character, chosen, problems))
            {
                return null;
            }
        }

        try
        {
            character.Experience = checked(character.Experience + experience);
            Evaluator evaluator = new(rules, dice);
            List<LevelGain> gains = [];
            if (rules.ExperienceSplit)
            {
                if (chosen is not null && !character.AdvancingClasses().Contains(chosen))
                {
                    // Changing class: the old classes stop, and the new one starts at its first level.
                    character.LeftClasses.AddRange(character.AdvancingClasses());
                    character.ClassExperience[chosen] = 0;
                    if (!Advance(rules, character, chosen, evaluator, gains, choices, boostChoices, problems, hooks))
                    {
                        return null;
                    }
                }

                Share(character, experience);
                foreach (Definition each in oneLevel && chosen is not null ? [chosen] : character.AdvancingClasses())
                {
                    while ((!oneLevel || gains.Count == 0) && character.ClassProgress(rules).First(progress => progress.Class == each) is { Next: decimal needed } progress && progress.Experience >= needed)
                    {
                        if (!Advance(rules, character, each, evaluator, gains, choices, boostChoices, problems, hooks))
                        {
                            if (hasHooks && gains.Count > 0)
                            {
                                return gains;
                            }

                            return null;
                        }
                    }
                }
            }

            while ((!oneLevel || gains.Count == 0) && !rules.ExperienceSplit)
            {
                // A class with no levels left stops here; the level waits for another class (see LevelWaiting).
                if ((chosen ?? character.LatestClass) is not Definition characterClass)
                {
                    break;
                }

                if (character.NextLevelExperience(rules, characterClass) is not decimal needed || character.Experience < needed)
                {
                    break;
                }

                int? maxClassLevels = ClassMaxLevel(rules, characterClass, character);
                if (maxClassLevels is int cap && character.ClassLevels().GetValueOrDefault(characterClass) >= cap)
                {
                    break;
                }

                if (!Advance(rules, character, characterClass, evaluator, gains, choices, boostChoices, problems, hooks))
                {
                    if (hasHooks && gains.Count > 0)
                    {
                        return gains;
                    }

                    return null;
                }
            }

            if (boostChoices.Count > 0)
            {
                problems.Add(new ModuleDiagnostic("character.boosts", $"No level reached grants boosts for {string.Join(", ", boostChoices)}; leave them out."));
                return hasHooks && gains.Count > 0 ? gains : null;
            }

            if (!NoneLeft(choices, problems))
            {
                return hasHooks && gains.Count > 0 ? gains : null;
            }

            return gains;
        }
        catch (Exception exception) when (exception is RuleFailure or OverflowException)
        {
            problems.Add(exception is RuleFailure failure
                ? failure.Diagnostic
                : new ModuleDiagnostic("character.number", "Experience or a track would become too large to be a number."));
            return null;
        }
    }

    /// <summary>Takes one level in <paramref name="characterClass"/>, raising the level track, then makes that level's choices.</summary>
    private static bool Advance(
        RuleSet rules,
        Character character,
        Definition characterClass,
        Evaluator evaluator,
        List<LevelGain> gains,
        List<Definition> choices,
        Queue<string> boostChoices,
        List<ModuleDiagnostic> problems,
        LevelHooks? hooks = null)
    {
        LevelSnapshot levelBefore = LevelSnapshot.Of(character);
        Action? rollbackHooks = hooks?.BeginRollback?.Invoke();
        List<Definition> choicesCopy = [.. choices];
        Queue<string> boostsCopy = new(boostChoices);
        Dictionary<Definition, decimal?> before = Maxima(rules, character, evaluator);
        Dictionary<Definition, decimal?> beforeCurrent = rules.Tracks.Values.ToDictionary(
            track => track,
            track => character.Tracks.TryGetValue(track.Id, out TrackValue? tv) ? tv.Current : null);

        if (hooks?.Before is Action<BeforeLevelUp> onBefore)
        {
            int currentLevel = character.Level;
            int currentClassLevel = character.ClassLevels().GetValueOrDefault(characterClass);
            onBefore(new BeforeLevelUp(characterClass, currentLevel, currentLevel + 1, currentClassLevel, currentClassLevel + 1));
        }

        if (TakeLevels(rules, character, [characterClass], evaluator, hooks?.LevelHp) is not [(decimal kept, decimal bonus)])
        {
            levelBefore.Restore(character);
            rollbackHooks?.Invoke();
            problems.Add(new ModuleDiagnostic("character.level-hp", $"{character.Name} doesn't take the level: the script that works out its hit points failed."));
            return false;
        }

        decimal gain = checked(kept + bonus);
        if (rules.LevelTrack is Definition levelTrack)
        {
            TrackValue value = character.Tracks[levelTrack.Id];
            value.Max = checked((value.Max ?? 0) + kept);
        }

        IReadOnlyDictionary<string, decimal>? grantAttributes = HasConditionalAdvancementGrants(rules)
            ? new Dictionary<string, decimal>(character.Attributes, StringComparer.Ordinal)
            : null;
        if (!Choose(rules, character, LevelGrants(rules, character, evaluator), choicesCopy, evaluator, problems)
            || !LevelBoosts(rules, character, evaluator, boostsCopy, problems))
        {
            levelBefore.Restore(character);
            rollbackHooks?.Invoke();
            return false;
        }

        if (grantAttributes is not null && character.Levels.Count > 0)
        {
            character.Levels[^1] = character.Levels[^1] with { Attributes = grantAttributes };
        }

        choices.Clear();
        choices.AddRange(choicesCopy);
        boostChoices.Clear();
        foreach (string item in boostsCopy)
        {
            boostChoices.Enqueue(item);
        }

        // Whatever the level (or pre-level stat gains, feats, boosts) raised a maximum by raises the current value too,
        // keeping independent pre-level healing separate from maximum growth while preventing a capped pre-level refill
        // from overflowing above the new maximum (R12021-1 / R12021-6).
        foreach ((Definition track, decimal? after) in Maxima(rules, character, evaluator))
        {
            if (before[track] is decimal was && after is decimal now && now > was)
            {
                TrackValue value = character.Tracks[track.Id];
                decimal nextCurrent = checked((value.Current ?? 0) + now - was);
                if ((beforeCurrent[track] ?? 0) <= was && nextCurrent > now)
                {
                    nextCurrent = now;
                }

                value.Current = nextCurrent;
            }
        }

        // Grant spendable ranked-skill points when configured on advancement.skills.points_per_level.
        if (rules.Advancement is Definition adv
            && rules.TryExpression(adv, "$.skills.points_per_level", out CompiledExpression? ptsExpr))
        {
            decimal granted = evaluator.Evaluate(ptsExpr!, new Scope(character.ToCreature(), null)).Number;
            int add = Math.Max(0, (int)Math.Floor(granted));
            if (add > 0)
            {
                character.SkillPoints = checked(character.SkillPoints + add);
            }
        }

        LevelGain levelGain = new(character.Level, characterClass, gain);
        gains.Add(levelGain);
        hooks?.Gained?.Invoke(levelGain);
        return true;
    }

    private static bool HasConditionalAdvancementGrants(RuleSet rules)
    {
        if (rules.Advancement is not Definition advancement)
        {
            return false;
        }

        return new[] { "grants", "level_boosts" }.Any(field =>
            advancement.Json.TryGetProperty(field, out JsonElement grants)
            && grants.EnumerateArray().Any(grant => grant.TryGetProperty("when", out _)));
    }

    /// <summary>Each track's maximum for the character now, or null where none is known.</summary>
    private static Dictionary<Definition, decimal?> Maxima(RuleSet rules, Character character, Evaluator evaluator)
    {
        Creature creature = character.ToCreature();
        return rules.Tracks.Values.ToDictionary(track => track, track => evaluator.KnownTrackMax(creature, track));
    }

    /// <summary>A multi-classed character's classes must be a combination its race lists in multiclasses.</summary>
    private static void CheckMulticlass(RuleSet rules, Definition race, List<Definition> classes, List<ModuleDiagnostic> problems)
    {
        if (!rules.ExperienceSplit)
        {
            problems.Add(new ModuleDiagnostic("character.multiclass", "Starting with several classes needs an advancement definition with experience \"split\"."));
            return;
        }

        List<List<Definition>> allowed = [];
        if (race.Json.TryGetProperty("multiclasses", out JsonElement combinations))
        {
            for (int index = 0; index < combinations.GetArrayLength(); index++)
            {
                allowed.Add(Enumerable.Range(0, combinations[index].GetArrayLength()).Select(item => rules.Reference(race, $"$.multiclasses[{index}][{item}]")).ToList());
            }
        }

        if (!allowed.Any(combination => combination.Count == classes.Count && combination.All(classes.Contains)))
        {
            string listed = allowed.Count == 0 ? "none" : string.Join("; ", allowed.Select(combination => string.Join("/", combination.Select(each => each.Id))));
            problems.Add(new ModuleDiagnostic("character.multiclass", $"{race.QualifiedId} can't combine {string.Join("/", classes.Select(each => each.Id))}. Its multi-class combinations: {listed}.", race.Module, race.File, "$.multiclasses"));
        }
    }

    /// <summary>
    /// Whether the character's next levels may go to <paramref name="characterClass"/>:
    /// its own classes always; a new class only under an advancement by
    /// character, and only if the race allows it and the character meets its
    /// requirements.
    /// </summary>
    private static bool CanTake(RuleSet rules, Character character, Definition characterClass, List<ModuleDiagnostic> problems)
    {
        if (character.ClassLevels().ContainsKey(characterClass))
        {
            return true;
        }

        if (character.Levels.Count > 0 && character.Class is null)
        {
            problems.Add(new ModuleDiagnostic("character.class", $"{character.Name} can't take a level in {characterClass.QualifiedId}: the levels it has are without a class, and a character's levels all have a class or all have none."));
            return false;
        }

        if (rules.ExperienceSplit)
        {
            Definition advancement = rules.Advancement!;
            if (!rules.TryExpression(advancement, "$.class_change", out CompiledExpression? change))
            {
                problems.Add(new ModuleDiagnostic("character.multiclass", $"{character.Name} can't change to {characterClass.QualifiedId}: {advancement.QualifiedId} has no class_change.", advancement.Module, advancement.File, "$"));
                return false;
            }

            Evaluator evaluator = new(rules, null);
            bool allowed;
            try
            {
                allowed = evaluator.Evaluate(change!, new Scope(character.ToCreature(), null, ClassLevel: 0, Class: characterClass)).Boolean;
            }
            catch (ExpressionException exception)
            {
                problems.Add(new ModuleDiagnostic("character.evaluate", exception.Message, advancement.Module, advancement.File, "$.class_change"));
                return false;
            }

            if (!allowed)
            {
                problems.Add(new ModuleDiagnostic("character.multiclass", $"{character.Name} can't change to {characterClass.QualifiedId}: {change!.Text}.", advancement.Module, advancement.File, "$.class_change"));
                return false;
            }

            int checkedBefore = problems.Count;
            CheckRaceClass(rules, character.Race, characterClass, problems);
            CheckClass(characterClass, character.Attributes, problems);
            return problems.Count == checkedBefore;
        }

        if (!rules.ExperienceByCharacter)
        {
            string why = rules.Advancement is Definition advancement
                ? $"{advancement.QualifiedId} counts experience by class"
                : "the module set has no advancement definition with experience \"character\"";
            problems.Add(new ModuleDiagnostic("character.multiclass", $"{character.Name} can't take a level in {characterClass.QualifiedId}: {why}, so a character keeps its one class."));
            return false;
        }

        int before = problems.Count;
        CheckRaceClass(rules, character.Race, characterClass, problems);
        CheckClass(characterClass, character.Attributes, problems);
        return problems.Count == before;
    }

    /// <summary>
    /// Adds a level in each of <paramref name="classes"/> (a new
    /// multi-classed character's first levels, or one level), then works out
    /// each one's hp, which is kept, and its hp_bonus as the character is now,
    /// which the level track's maximum recomputes. Gains read the character
    /// with all the new levels, so a multi-classed character's first levels
    /// see every class.
    /// </summary>
    internal static List<(decimal Kept, decimal Bonus)>? TakeLevels(
        RuleSet rules,
        Character character,
        List<Definition> classes,
        Evaluator evaluator,
        Func<LevelHpRequest, LevelHp?>? resolveLevelHp = null)
    {
        int first = character.Levels.Count;
        foreach (Definition characterClass in classes)
        {
            character.Levels.Add(new LevelTaken(characterClass, 0, []));
        }

        Dictionary<Definition, int> levels = character.ClassLevels();
        List<(decimal Kept, decimal Bonus)> gains = [];
        for (int index = 0; index < classes.Count; index++)
        {
            Definition characterClass = classes[index];
            int classLevel = levels[characterClass];
            int tableLen = characterClass.Json.GetProperty("levels").GetArrayLength();
            LevelHp? customKept = resolveLevelHp?.Invoke(new LevelHpRequest(characterClass, character.Level, classLevel));
            if (ReferenceEquals(customKept, LevelHp.Failed))
            {
                return null;
            }

            Creature creature = character.ToCreature();
            Scope scope = new(creature, null, ClassLevel: classLevel, Class: characterClass);
            decimal kept;
            if (customKept is not null)
            {
                kept = customKept.Kept;
            }
            else
            {
                string? keptPath = classLevel <= tableLen
                    ? $"$.levels[{classLevel - 1}].hp"
                    : rules.TryExpression(characterClass, "$.hp_formula", out _)
                        ? "$.hp_formula"
                        : tableLen > 0
                            ? $"$.levels[{tableLen - 1}].hp"
                            : null;
                kept = keptPath is not null && rules.TryExpression(characterClass, keptPath, out _)
                    ? EvaluateValue(rules, evaluator, characterClass, keptPath, scope).Number
                    : 0;
            }

            // Dynamic class hp_bonus always stays owned by the class definition & Evaluator.LevelBonus (R12021-4).
            string? bonusPath = classLevel <= tableLen
                ? $"$.levels[{classLevel - 1}].hp_bonus"
                : rules.TryExpression(characterClass, "$.hp_bonus_formula", out _)
                    ? "$.hp_bonus_formula"
                    : tableLen > 0
                        ? $"$.levels[{tableLen - 1}].hp_bonus"
                        : null;
            decimal bonus = bonusPath is not null && rules.TryExpression(characterClass, bonusPath, out _)
                ? EvaluateValue(rules, evaluator, characterClass, bonusPath, scope).Number
                : 0;

            character.Levels[first + index] = character.Levels[first + index] with { Gain = kept };
            gains.Add((kept, bonus));
        }

        return gains;
    }

    /// <summary>
    /// The choices the character's latest level grants: the advancement's
    /// grants whose "when" holds now, then the class level's.
    /// </summary>
    internal static List<Grant> LevelGrants(RuleSet rules, Character character, Evaluator evaluator)
    {
        List<Grant> grants = [];
        if (rules.Advancement is Definition advancement && advancement.Json.TryGetProperty("grants", out JsonElement advancementGrants))
        {
            for (int index = 0; index < advancementGrants.GetArrayLength(); index++)
            {
                string path = $"$.grants[{index}]";
                if (Holds(rules, evaluator, advancement, $"{path}.when", character.ToCreature()))
                {
                    grants.Add(Grant(advancementGrants[index], $"level {character.Level} ({advancement.QualifiedId})"));
                }
            }
        }

        if (character.LatestClass is Definition characterClass)
        {
            int classLevel = character.ClassLevels()[characterClass];
            JsonElement levels = characterClass.Json.GetProperty("levels");
            if (classLevel >= 1 && classLevel <= levels.GetArrayLength())
            {
                grants.AddRange(Grants(levels[classLevel - 1], "grants", $"{characterClass.Name} level {classLevel}"));
            }
        }

        return grants;
    }

    private static List<Grant> Grants(JsonElement owner, string field, string from)
    {
        return owner.TryGetProperty(field, out JsonElement grants) ? grants.EnumerateArray().Select(grant => Grant(grant, from)).ToList() : [];
    }

    private static Grant Grant(JsonElement grant, string from)
    {
        int count = grant.TryGetProperty("count", out JsonElement given) ? given.GetInt32() : 1;
        IReadOnlyList<string> kinds = grant.TryGetProperty("kinds", out JsonElement several)
            ? several.EnumerateArray().Select(kind => kind.GetString()!).ToList()
            : [grant.GetProperty("kind").GetString()!];
        return new Grant(kinds, count, from);
    }

    /// <summary>
    /// Fills each grant from <paramref name="choices"/>: the first features
    /// left of its kind, each one's requirements met and not taken twice
    /// unless repeatable. The chosen features join the latest level.
    /// </summary>
    internal static bool ChooseForClassChange(
        RuleSet rules,
        Character character,
        List<Grant> grants,
        List<Definition> choices,
        Evaluator evaluator,
        List<ModuleDiagnostic> problems)
    {
        return Choose(rules, character, grants, choices, evaluator, problems) && NoneLeft(choices, problems);
    }

    internal static bool Choose(RuleSet rules, Character character, List<Grant> grants, List<Definition> choices, Evaluator evaluator, List<ModuleDiagnostic> problems)
    {
        foreach (Grant grant in grants)
        {
            for (int made = 0; made < grant.Count; made++)
            {
                Definition? feature = choices.FirstOrDefault(grant.Takes);
                if (feature is null)
                {
                    List<string> offered = rules.OfType(DefinitionTypes.Feature)
                        .Where(candidate => grant.Takes(candidate) && Problem(rules, character, candidate, evaluator) is null)
                        .Select(candidate => candidate.QualifiedId)
                        .ToList();
                    problems.Add(new ModuleDiagnostic(
                        "character.feature",
                        $"{grant.From} grants {grant.Count} {grant.KindText} for {character.Name}, so choose {(grant.Count - made == 1 ? "one" : $"{grant.Count - made} more")} with --feature. {Offer(grant.KindText, offered)}"));
                    return false;
                }

                choices.Remove(feature);
                if (Problem(rules, character, feature, evaluator) is ModuleDiagnostic problem)
                {
                    problems.Add(problem);
                    return false;
                }

                LevelTaken latest = character.Levels[^1];
                character.Levels[^1] = latest with { Features = [.. latest.Features, feature] };
            }
        }

        return true;
    }

    /// <summary>
    /// The advancement's level boosts for the latest level: each grant whose
    /// "when" holds takes its count of attributes from <paramref name="chosen"/>,
    /// all different, and raises each by its amounts table at the current score.
    /// </summary>
    private static bool LevelBoosts(RuleSet rules, Character character, Evaluator evaluator, Queue<string> chosen, List<ModuleDiagnostic> problems)
    {
        if (rules.Advancement is not Definition advancement || !advancement.Json.TryGetProperty("level_boosts", out JsonElement grants))
        {
            return true;
        }

        List<string> boosted = [];
        for (int index = 0; index < grants.GetArrayLength(); index++)
        {
            string path = $"$.level_boosts[{index}]";
            if (!Holds(rules, evaluator, advancement, $"{path}.when", character.ToCreature()))
            {
                continue;
            }

            Definition amounts = rules.Reference(advancement, $"{path}.amounts");
            int count = grants[index].GetProperty("count").GetInt32();
            HashSet<string> thisGrant = [];
            for (int made = 0; made < count; made++)
            {
                string from = $"level {character.Level} ({advancement.QualifiedId})";
                if (!chosen.TryDequeue(out string? attribute))
                {
                    List<string> open = character.Attributes.Keys.Where(id => !thisGrant.Contains(id)).ToList();
                    problems.Add(new ModuleDiagnostic("character.boosts", $"{from} grants {count} boosts for {character.Name}, so give {count - made} more with --boosts; any of {string.Join(", ", open)}, each once.", advancement.Module, advancement.File, path));
                    return false;
                }

                if (!character.Attributes.TryGetValue(attribute, out decimal score))
                {
                    problems.Add(new ModuleDiagnostic("character.boosts", $"'{attribute}' is not an attribute. Attributes: {string.Join(", ", character.Attributes.Keys)}."));
                    return false;
                }

                if (!thisGrant.Add(attribute))
                {
                    problems.Add(new ModuleDiagnostic("character.boosts", $"{from} boosts {count} different attributes, but {attribute} is given twice.", advancement.Module, advancement.File, path));
                    return false;
                }

                if (rules.Tables[amounts].Lookup([Value.Of(score)]) is not Value raise)
                {
                    problems.Add(new ModuleDiagnostic("character.boosts", $"{amounts.QualifiedId} has no amount for {attribute} {score}.", amounts.Module, amounts.File, "$.rows"));
                    return false;
                }

                decimal max = rules.Stats[attribute].Definition.Json.GetProperty("max").GetDecimal();
                if (score + raise.Number > max)
                {
                    problems.Add(new ModuleDiagnostic("character.boosts", $"A boost would take {attribute} to {score + raise.Number}, above its maximum {max}; boost another attribute."));
                    return false;
                }

                character.Attributes[attribute] = score + raise.Number;
                boosted.Add(attribute);
            }
        }

        if (boosted.Count > 0)
        {
            character.Levels[^1] = character.Levels[^1] with { Boosts = boosted };
        }

        return true;
    }

    /// <summary>Why the character can't choose <paramref name="feature"/> now: it has it and it isn't repeatable, or it misses the requirements.</summary>
    internal static ModuleDiagnostic? Problem(RuleSet rules, Character character, Definition feature, Evaluator evaluator)
    {
        bool repeatable = feature.Json.TryGetProperty("repeatable", out JsonElement repeat) && repeat.GetBoolean();
        if (!repeatable && character.Features.Contains(feature))
        {
            return new ModuleDiagnostic("character.feature", $"{character.Name} already has {feature.QualifiedId}, and it isn't repeatable.", feature.Module, feature.File, "$");
        }

        if (rules.TryExpression(feature, "$.requirements", out CompiledExpression? requirements)
            && !Holds(rules, evaluator, feature, "$.requirements", character.ToCreature()))
        {
            return new ModuleDiagnostic(
                "character.feature",
                $"{character.Name} doesn't meet {feature.QualifiedId}'s requirements: {requirements!.Text}.",
                feature.Module,
                feature.File,
                "$.requirements");
        }

        return null;
    }

    private static string Offer(string kind, List<string> offered)
    {
        return offered.Count == 0 ? $"No {kind} is open to the character now." : $"Open to the character: {string.Join(", ", offered)}.";
    }

    /// <summary>Every feature given must have filled a grant.</summary>
    private static bool NoneLeft(List<Definition> choices, List<ModuleDiagnostic> problems)
    {
        foreach (Definition extra in choices)
        {
            problems.Add(new ModuleDiagnostic("character.feature", $"Nothing granted a {extra.Json.GetProperty("kind").GetString()} for {extra.QualifiedId}; leave it out, or give it at a level that grants one."));
        }

        return choices.Count == 0;
    }

    private static List<Definition>? FindFeatures(RuleSet rules, IReadOnlyList<string>? ids, List<ModuleDiagnostic> problems)
    {
        int before = problems.Count;
        List<Definition> found = [];
        foreach (string id in ids ?? [])
        {
            if (Find(rules, DefinitionTypes.Feature, id, "feature", problems) is Definition feature)
            {
                found.Add(feature);
            }
        }

        return problems.Count == before ? found : null;
    }

    /// <summary>Gives every track the character lacks its starting value (normally its maximum).</summary>
    internal static void StartTracks(RuleSet rules, Character character, Evaluator evaluator)
    {
        Creature creature = character.ToCreature();
        foreach (Definition track in rules.Tracks.Values)
        {
            string path = track.Json.TryGetProperty("start", out _) ? "$.start" : "$.max";
            Located(track, path, () =>
            {
                evaluator.StartTrack(creature, track);
                return true;
            });
            TrackValue value = character.Tracks.TryGetValue(track.Id, out TrackValue? existing) ? existing : new TrackValue();
            value.Current ??= creature.Track(track.Id).Current;
            character.Tracks[track.Id] = value;
        }
    }

    /// <summary>Initializes declared starting named resource pools and character-scoped keyed maps from the character's race and starting classes (R12003-2).</summary>
    internal static void InitializeStartingPoolsAndMaps(RuleSet rules, Character character, Evaluator evaluator)
    {
        Creature creature = character.ToCreature();
        IEnumerable<Definition> sources = (character.Race is Definition race ? new[] { race } : Array.Empty<Definition>())
            .Concat(character.ClassLevels().Keys);
        foreach (Definition source in sources)
        {
            if (source.Json.TryGetProperty("pools", out JsonElement poolsEl) && poolsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty entry in poolsEl.EnumerateObject())
                {
                    decimal amount = Math.Max(0m, Located(source, $"$.pools.{entry.Name}", () =>
                        evaluator.Evaluate(rules.Expression(source, $"$.pools.{entry.Name}"), new Scope(creature, null)).Number));
                    if (character.Pools.TryGetValue(entry.Name, out Combat.ResourcePoolValue? existing))
                    {
                        existing.Max += amount;
                        existing.Current += amount;
                    }
                    else
                    {
                        character.Pools[entry.Name] = new Combat.ResourcePoolValue { Current = amount, Max = amount };
                    }
                }
            }

            if (source.Json.TryGetProperty("starting_maps", out JsonElement mapsEl) && mapsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty mapProp in mapsEl.EnumerateObject())
                {
                    if (mapProp.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (!character.Maps.TryGetValue(mapProp.Name, out SortedDictionary<string, decimal>? map))
                    {
                        map = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
                        character.Maps[mapProp.Name] = map;
                    }

                    foreach (JsonProperty kv in mapProp.Value.EnumerateObject())
                    {
                        decimal val = Located(source, $"$.starting_maps.{mapProp.Name}.{kv.Name}", () =>
                            evaluator.Evaluate(rules.Expression(source, $"$.starting_maps.{mapProp.Name}.{kv.Name}"), new Scope(creature, null)).Number);
                        map[kv.Name] = map.TryGetValue(kv.Name, out decimal cur) ? cur + val : val;
                    }
                }
            }
        }
    }

    private static T Located<T>(Definition definition, string path, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (ExpressionException exception)
        {
            throw new RuleFailure(new ModuleDiagnostic("character.evaluate", exception.Message, definition.Module, definition.File, path));
        }
    }

    /// <summary>Evaluates a definition's expression; a failure names the definition, file and path.</summary>
    private static decimal Evaluate(RuleSet rules, Evaluator evaluator, Definition definition, string path, Creature? self)
    {
        return EvaluateValue(rules, evaluator, definition, path, self).Number;
    }

    /// <summary>Evaluates a definition's boolean expression, such as a requirement.</summary>
    private static bool Holds(RuleSet rules, Evaluator evaluator, Definition definition, string path, Creature self)
    {
        return EvaluateValue(rules, evaluator, definition, path, self).Boolean;
    }

    internal static Value EvaluateValue(RuleSet rules, Evaluator evaluator, Definition definition, string path, Creature? self)
    {
        return EvaluateValue(rules, evaluator, definition, path, new Scope(self, null));
    }

    private static Value EvaluateValue(RuleSet rules, Evaluator evaluator, Definition definition, string path, Scope scope)
    {
        try
        {
            return evaluator.Evaluate(rules.Expression(definition, path), scope);
        }
        catch (ExpressionException exception)
        {
            throw new RuleFailure(new ModuleDiagnostic(
                "character.evaluate",
                $"In '{rules.Expression(definition, path).Text}': {exception.Message}",
                definition.Module,
                definition.File,
                path));
        }
    }

    private static void CheckRaceClass(RuleSet rules, Definition? race, Definition characterClass, List<ModuleDiagnostic> problems)
    {
        if (race is null || !race.Json.TryGetProperty("classes", out _))
        {
            return;
        }

        int index = 0;
        bool allowed = false;
        foreach (JsonElement _ in race.Json.GetProperty("classes").EnumerateArray())
        {
            allowed |= rules.Reference(race, $"$.classes[{index}]") == characterClass;
            index++;
        }

        if (!allowed)
        {
            string classes = string.Join(", ", race.Json.GetProperty("classes").EnumerateArray().Select(entry => entry.GetString()));
            problems.Add(new ModuleDiagnostic("character.race", $"{race.QualifiedId} can't take the class {characterClass.QualifiedId}. Its classes: {classes}.", race.Module, race.File, "$.classes"));
        }
    }

    private static void CheckClass(Definition characterClass, IReadOnlyDictionary<string, decimal> scores, List<ModuleDiagnostic> problems)
    {
        if (!characterClass.Json.TryGetProperty("requirements", out JsonElement requirements))
        {
            return;
        }

        foreach (JsonProperty requirement in requirements.EnumerateObject())
        {
            decimal minimum = requirement.Value.GetDecimal();
            if (scores[requirement.Name] < minimum)
            {
                problems.Add(new ModuleDiagnostic(
                    "character.class",
                    $"{characterClass.QualifiedId} needs {requirement.Name} {minimum} or more, but it is {scores[requirement.Name]}.",
                    characterClass.Module,
                    characterClass.File,
                    $"$.requirements.{requirement.Name}"));
            }
        }
    }

    private static Definition? Find(RuleSet rules, DefinitionType type, string reference, string field, List<ModuleDiagnostic> problems)
    {
        Definition? found = rules.Find(type, reference, out string? problem);
        if (found is null)
        {
            problems.Add(new ModuleDiagnostic("character.reference", $"{field}: {problem}"));
        }

        return found;
    }

    private static (JsonElement Element, string Path)? ImprovementCheck(RuleSet rules, string skill)
    {
        if (rules.Advancement is not Definition advancement
            || !advancement.Json.TryGetProperty("improvement", out JsonElement improvement)
            || !improvement.TryGetProperty("checks", out JsonElement checks))
        {
            return null;
        }

        for (int index = 0; index < checks.GetArrayLength(); index++)
        {
            string path = $"$.improvement.checks[{index}]";
            if (checks[index].GetProperty("skill").GetString() == skill)
            {
                return (checks[index], path);
            }
        }

        return null;
    }

    private static void AddStatBonus(RuleSet rules, Character character, string skill, decimal amount)
    {
        if (rules.Stats[skill].IsAttribute)
        {
            character.Attributes[skill] = character.Attributes.GetValueOrDefault(skill) + amount;
        }
        else
        {
            character.StatBonuses[skill] = character.StatBonuses.GetValueOrDefault(skill) + amount;
        }
    }

    private static void SetStatValue(RuleSet rules, Character character, string skill, decimal desired)
    {
        if (rules.Stats[skill].IsAttribute)
        {
            character.Attributes[skill] = desired;
            character.StatBonuses.Remove(skill);
            return;
        }

        Creature baseline = character.ToCreature();
        baseline.AdvancementBonuses.Remove(skill);
        Evaluator evaluator = new(rules, null);
        decimal baseValue = evaluator.Stat(baseline, skill).Number;
        decimal bonus = desired - baseValue;
        if (bonus == 0)
        {
            character.StatBonuses.Remove(skill);
        }
        else
        {
            character.StatBonuses[skill] = bonus;
        }
    }
}
