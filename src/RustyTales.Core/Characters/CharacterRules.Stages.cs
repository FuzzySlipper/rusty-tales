using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Characters;

public static partial class CharacterRules
{
    private sealed class CreationHookState
    {
        public int? Age { get; set; }

        public Dictionary<string, JsonNode?> StageChoices { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, JsonNode?> Context { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, SortedDictionary<string, decimal>> PendingMaps { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, SortedSet<int>> PendingBitsets { get; } = new(StringComparer.Ordinal);

        public bool FlushedToCharacter { get; set; }
    }

    private sealed record CreationItemGrant(
        string ItemId,
        Dictionary<string, JsonElement>? State = null,
        string? Name = null,
        string? UnknownName = null,
        decimal? Cost = null,
        decimal? Weight = null,
        Dictionary<string, Value>? Props = null,
        List<string>? Spells = null);

    private sealed record CreationStepDirective(
        string? Error = null,
        Dictionary<string, decimal>? Attributes = null,
        Dictionary<string, string>? Traits = null,
        decimal? BonusBudget = null,
        int? BonusCap = null,
        Dictionary<string, decimal>? AutoSpend = null,
        Dictionary<string, decimal>? PoolBudgets = null,
        Dictionary<string, decimal>? StatBonuses = null,
        Dictionary<string, int>? RankedSkills = null,
        JsonNode? Choices = null,
        List<CreationItemGrant>? Equipment = null,
        List<CreationItemGrant>? Pack = null,
        List<string>? Spells = null,
        string? Portrait = null);

    private static DomainContext? BuildCreationHookContext(RuleSet rules, DiceRoller dice)
    {
        if (rules.Scripts is null)
        {
            return null;
        }

        return new DomainContext(DomainState.New(rules.Domains), rules, rules.Domains, dice, [], rules.Scripts);
    }

    private static bool ResolveCreationTraits(
        RuleSet rules,
        Definition creation,
        CreationRequest request,
        Definition? race,
        IReadOnlyList<Definition> classes,
        Dictionary<string, decimal> scores,
        Dictionary<string, string> resolvedTraits,
        Dictionary<string, decimal> traitStatModifiers,
        HashSet<string> traitTags,
        DomainContext? hookContext,
        CreationHookState hookState,
        List<ModuleDiagnostic> problems)
    {
        if (request.Traits is not null)
        {
            foreach ((string k, string v) in request.Traits)
            {
                if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                {
                    resolvedTraits[k.Trim()] = v.Trim();
                }
            }
        }

        if (!RunCreationStepHook(
            rules, hookContext, "traits", creation, request.Name, race, classes,
            resolvedTraits, scores, null, null, request.BonusAllocations, null, request.PoolAllocations, request.SpellPicks, request.EquipmentPicks, null,
            hookState, out CreationStepDirective? directive, problems))
        {
            return false;
        }

        ApplyStepAttributeAndTraitOverrides(directive, scores, resolvedTraits);

        if (!creation.Json.TryGetProperty("traits", out JsonElement traitsEl) || traitsEl.ValueKind != JsonValueKind.Array)
        {
            return true;
        }

        int ti = 0;
        foreach (JsonElement traitEl in traitsEl.EnumerateArray())
        {
            string traitId = traitEl.GetProperty("id").GetString()!;
            string traitName = traitEl.GetProperty("name").GetString()!;
            bool required = traitEl.TryGetProperty("required", out JsonElement reqEl) && reqEl.ValueKind == JsonValueKind.True;
            string? defaultOpt = traitEl.TryGetProperty("default", out JsonElement defEl) && defEl.ValueKind == JsonValueKind.String
                ? defEl.GetString()
                : null;

            string? chosen = resolvedTraits.TryGetValue(traitId, out string? given) && !string.IsNullOrWhiteSpace(given)
                ? given
                : defaultOpt;

            if (string.IsNullOrWhiteSpace(chosen))
            {
                if (required)
                {
                    problems.Add(new ModuleDiagnostic(
                        "character.trait",
                        $"Character creation '{creation.QualifiedId}' requires choosing trait '{traitId}' ({traitName}).",
                        creation.Module,
                        creation.File,
                        $"$.traits[{ti}]"));
                }

                ti++;
                continue;
            }

            JsonElement? matchedOption = null;
            List<string> validIds = [];
            foreach (JsonElement optEl in traitEl.GetProperty("options").EnumerateArray())
            {
                string optId = optEl.GetProperty("id").GetString()!;
                validIds.Add(optId);
                if (string.Equals(optId, chosen, StringComparison.OrdinalIgnoreCase))
                {
                    matchedOption = optEl;
                    chosen = optId;
                }
            }

            if (matchedOption is not JsonElement opt)
            {
                problems.Add(new ModuleDiagnostic(
                    "character.trait",
                    $"'{chosen}' is not a valid option for trait '{traitId}'. Options: {string.Join(", ", validIds)}.",
                    creation.Module,
                    creation.File,
                    $"$.traits[{ti}].options"));
                ti++;
                continue;
            }

            resolvedTraits[traitId] = chosen;
            if (opt.TryGetProperty("modifiers", out JsonElement modsEl) && modsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty mod in modsEl.EnumerateObject())
                {
                    if (mod.Value.TryGetDecimal(out decimal delta))
                    {
                        traitStatModifiers[mod.Name] = checked(traitStatModifiers.GetValueOrDefault(mod.Name) + delta);
                    }
                }
            }

            if (opt.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement tagItem in tagsEl.EnumerateArray())
                {
                    if (tagItem.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tagItem.GetString()))
                    {
                        traitTags.Add(tagItem.GetString()!.Trim());
                    }
                }
            }

            ti++;
        }

        return problems.Count == 0;
    }

    private static decimal? AttributeUpperBound(RuleSet rules, Definition? race, string attr, out string? source)
    {
        decimal? bound = null;
        source = null;
        if (rules.Stats.TryGetValue(attr, out Stat? statInfo)
            && statInfo.Definition.Json.TryGetProperty("max", out JsonElement statMaxEl)
            && statMaxEl.TryGetDecimal(out decimal statMax))
        {
            bound = statMax;
            source = $"attribute maximum {statMax}";
        }

        if (race is not null
            && race.Json.TryGetProperty("ability_limits", out JsonElement limits)
            && limits.ValueKind == JsonValueKind.Object
            && limits.TryGetProperty(attr, out JsonElement attrLimit)
            && attrLimit.ValueKind == JsonValueKind.Array
            && attrLimit.GetArrayLength() >= 2
            && attrLimit[1].TryGetDecimal(out decimal raceMax)
            && (bound is null || raceMax < bound.Value))
        {
            bound = raceMax;
            source = $"{race.QualifiedId} maximum {raceMax}";
        }

        return bound;
    }

    private static bool ApplyBonusPointsStage(
        RuleSet rules,
        Definition creation,
        CreationRequest request,
        Definition? race,
        IReadOnlyList<Definition> classes,
        Dictionary<string, decimal> scores,
        Dictionary<string, string> resolvedTraits,
        Evaluator evaluator,
        DomainContext? hookContext,
        CreationHookState hookState,
        out decimal? resolvedBudget,
        out int? resolvedCap,
        List<ModuleDiagnostic> problems)
    {
        resolvedBudget = null;
        resolvedCap = null;
        bool hasDeclaredBonus = creation.Json.TryGetProperty("bonus_points", out JsonElement bpEl) && bpEl.ValueKind == JsonValueKind.Object;
        decimal? bonusBudget = null;
        int? bonusCap = null;
        bool autoSpend = false;

        if (hasDeclaredBonus)
        {
            Creature draftCreature = BuildDraftCreature(race, classes, scores, resolvedTraits, hookState.Age ?? 0);
            bonusBudget = evaluator.Evaluate(rules.Expression(creation, "$.bonus_points.roll"), new Scope(draftCreature, null)).Number;
            if (bonusBudget < 0m)
            {
                bonusBudget = 0m;
            }

            if (bpEl.TryGetProperty("cap", out JsonElement capEl) && capEl.TryGetInt32(out int parsedCap))
            {
                bonusCap = parsedCap;
            }

            autoSpend = bpEl.TryGetProperty("auto_spend", out JsonElement autoEl) && autoEl.ValueKind == JsonValueKind.True;
        }

        if (!RunCreationStepHook(
            rules, hookContext, "bonus", creation, request.Name, race, classes,
            resolvedTraits, scores, bonusBudget, bonusCap, request.BonusAllocations, null, request.PoolAllocations, request.SpellPicks, request.EquipmentPicks, null,
            hookState, out CreationStepDirective? directive, problems))
        {
            return false;
        }

        ApplyStepAttributeAndTraitOverrides(directive, scores, resolvedTraits);
        if (directive?.BonusBudget is decimal hookBudget)
        {
            bonusBudget = Math.Max(0m, hookBudget);
        }

        if (directive?.BonusCap is int hookCap)
        {
            bonusCap = hookCap;
        }

        resolvedBudget = bonusBudget;
        resolvedCap = bonusCap;

        bool hasAllocations = request.BonusAllocations is not null && request.BonusAllocations.Count > 0;
        if (!hasDeclaredBonus && directive?.BonusBudget is null && directive?.AutoSpend is null && !hasAllocations)
        {
            return true;
        }

        decimal remaining = bonusBudget ?? 0m;

        // 1. Apply explicit hook auto_spend or declared class-minimum auto_spend.
        if (directive?.AutoSpend is Dictionary<string, decimal> hookAuto)
        {
            foreach ((string attr, decimal amount) in hookAuto)
            {
                if (!scores.ContainsKey(attr))
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Bonus auto_spend named unknown attribute '{attr}'.", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                if (amount < 0m || amount > remaining)
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Bonus auto_spend of {amount} on '{attr}' exceeds available bonus points ({remaining}).", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                decimal nextScore = checked(scores[attr] + amount);
                if (bonusCap is int cap && nextScore > cap)
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Bonus auto_spend pushes '{attr}' to {nextScore}, above cap {cap}.", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                if (AttributeUpperBound(rules, race, attr, out string? upperSource) is decimal upper && nextScore > upper)
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Bonus auto_spend pushes '{attr}' to {nextScore}, above {upperSource}.", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                scores[attr] = nextScore;
                remaining = checked(remaining - amount);
            }
        }
        else if (autoSpend && classes.Count > 0)
        {
            Dictionary<string, decimal> needed = new(StringComparer.Ordinal);
            foreach (Definition cls in classes)
            {
                if (!cls.Json.TryGetProperty("requirements", out JsonElement reqs) || reqs.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (JsonProperty req in reqs.EnumerateObject())
                {
                    if (!scores.TryGetValue(req.Name, out decimal cur))
                    {
                        continue;
                    }

                    decimal min = req.Value.GetDecimal();
                    if (min > cur)
                    {
                        decimal deficit = checked(min - cur);
                        if (!needed.TryGetValue(req.Name, out decimal existing) || deficit > existing)
                        {
                            needed[req.Name] = deficit;
                        }
                    }
                }
            }

            decimal totalNeeded = needed.Values.Sum();
            if (totalNeeded > remaining)
            {
                problems.Add(new ModuleDiagnostic(
                    "character.bonus",
                    $"Class requirements need {totalNeeded} bonus points, but only {remaining} were rolled.",
                    creation.Module,
                    creation.File,
                    "$.bonus_points"));
                return false;
            }

            foreach ((string attr, decimal deficit) in needed)
            {
                decimal nextScore = checked(scores[attr] + deficit);
                if (bonusCap is int cap && nextScore > cap)
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Class requirement for '{attr}' ({nextScore}) exceeds bonus cap {cap}.", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                if (AttributeUpperBound(rules, race, attr, out string? upperSource) is decimal upper && nextScore > upper)
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Class requirement for '{attr}' ({nextScore}) exceeds {upperSource}.", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                scores[attr] = nextScore;
                remaining = checked(remaining - deficit);
            }
        }

        // 2. Apply manual caller bonus allocations.
        if (request.BonusAllocations is not null)
        {
            foreach ((string attr, decimal amount) in request.BonusAllocations)
            {
                if (!scores.ContainsKey(attr))
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Bonus allocation named unknown attribute '{attr}'.", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                if (amount < 0m)
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Bonus allocation on '{attr}' cannot be negative ({amount}).", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                if (amount > remaining)
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Bonus allocation of {amount} on '{attr}' exceeds remaining bonus points ({remaining}).", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                decimal nextScore = checked(scores[attr] + amount);
                if (bonusCap is int cap && nextScore > cap)
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Bonus allocation pushes '{attr}' to {nextScore}, above cap {cap}.", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                if (AttributeUpperBound(rules, race, attr, out string? upperSource) is decimal upper && nextScore > upper)
                {
                    problems.Add(new ModuleDiagnostic("character.bonus", $"Bonus allocation pushes '{attr}' to {nextScore}, above {upperSource}.", creation.Module, creation.File, "$.bonus_points"));
                    return false;
                }

                scores[attr] = nextScore;
                remaining = checked(remaining - amount);
            }
        }

        // R12007-1: Export the effective remaining bonus budget after auto-spend and manual allocations.
        resolvedBudget = remaining;
        return problems.Count == 0;
    }

    private sealed class EvaluatedSkillPool
    {
        public required string Id { get; init; }

        public decimal Budget { get; set; }

        public decimal? Cap { get; init; }

        public HashSet<string>? AllowedSkills { get; init; }

        public string? AliasPool { get; init; }

        public decimal Spent { get; set; }
    }

    private static bool SpendNamedSkillPools(
        RuleSet rules,
        Definition creation,
        Character character,
        IReadOnlyList<Definition> classes,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>>? allocations,
        Evaluator evaluator,
        DomainContext? hookContext,
        CreationHookState hookState,
        Dictionary<string, decimal> observedPoolBudgets,
        List<ModuleDiagnostic> problems)
    {
        bool hasDeclaredPools = creation.Json.TryGetProperty("skill_pools", out JsonElement poolsEl) && poolsEl.ValueKind == JsonValueKind.Array;
        Dictionary<string, EvaluatedSkillPool> pools = new(StringComparer.Ordinal);
        List<EvaluatedSkillPool> orderedPools = [];

        if (hasDeclaredPools)
        {
            Creature self = character.ToCreature();
            int pi = 0;
            foreach (JsonElement poolEl in poolsEl.EnumerateArray())
            {
                string poolId = poolEl.GetProperty("id").GetString()!;
                decimal budget = Math.Max(0m, evaluator.Evaluate(rules.Expression(creation, $"$.skill_pools[{pi}].budget"), new Scope(self, null)).Number);
                decimal? cap = poolEl.TryGetProperty("cap", out JsonElement capEl) && capEl.TryGetDecimal(out decimal c) ? c : null;
                string? aliasPool = poolEl.TryGetProperty("alias_pool", out JsonElement alEl) && alEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(alEl.GetString())
                    ? alEl.GetString()!.Trim()
                    : null;

                HashSet<string>? allowed = null;
                bool hasClassSkills = poolEl.TryGetProperty("class_skills", out JsonElement classSkillsEl) && classSkillsEl.ValueKind == JsonValueKind.Object;
                bool matchedClassMask = false;
                if (hasClassSkills)
                {
                    HashSet<string> classAllowed = new(StringComparer.Ordinal);
                    foreach (Definition cls in classes)
                    {
                        foreach (JsonProperty prop in classSkillsEl.EnumerateObject())
                        {
                            if (string.Equals(prop.Name, cls.Id, StringComparison.Ordinal)
                                || string.Equals(prop.Name, cls.QualifiedId, StringComparison.Ordinal))
                            {
                                matchedClassMask = true;
                                foreach (JsonElement sk in prop.Value.EnumerateArray())
                                {
                                    if (sk.GetString() is string sid && !string.IsNullOrWhiteSpace(sid))
                                    {
                                        classAllowed.Add(sid.Trim());
                                    }
                                }
                            }
                        }
                    }

                    if (matchedClassMask)
                    {
                        allowed = classAllowed;
                    }
                }

                if (!matchedClassMask && poolEl.TryGetProperty("skills", out JsonElement skillsEl) && skillsEl.ValueKind == JsonValueKind.Array)
                {
                    allowed = new HashSet<string>(StringComparer.Ordinal);
                    foreach (JsonElement sk in skillsEl.EnumerateArray())
                    {
                        if (sk.GetString() is string sid && !string.IsNullOrWhiteSpace(sid))
                        {
                            allowed.Add(sid.Trim());
                        }
                    }
                }
                else if (hasClassSkills && !matchedClassMask)
                {
                    // R12007-5: A class_skills-masked pool with no fallback `skills` list denies spending for unmatched classes.
                    allowed = new HashSet<string>(StringComparer.Ordinal);
                }

                EvaluatedSkillPool evaluated = new()
                {
                    Id = poolId,
                    Budget = budget,
                    Cap = cap,
                    AllowedSkills = allowed,
                    AliasPool = aliasPool,
                };
                pools[poolId] = evaluated;
                orderedPools.Add(evaluated);
                pi++;
            }
        }

        // R12007-1: Populate initial evaluated pool budgets before invoking creation.step("skills")
        // so hook refusals returning { choices, error } also deliver current pool budgets.
        foreach (EvaluatedSkillPool pool in orderedPools)
        {
            observedPoolBudgets[pool.Id] = pool.Budget;
        }

        // R12007-1: Always invoke creation.step("skills"), even when no static skill_pools are declared,
        // so rulesets can publish choices, adjust pool budgets, or apply authored skill math in TS.
        Dictionary<string, decimal> budgetMap = orderedPools.ToDictionary(p => p.Id, p => p.Budget, StringComparer.Ordinal);
        if (!RunCreationStepHook(
            rules, hookContext, "skills", creation, character.Name, character.Race, classes,
            character.Traits, character.Attributes, null, null, null, budgetMap, allocations, null, null, character,
            hookState, out CreationStepDirective? directive, problems))
        {
            return false;
        }

        HashSet<string> rankedSkillIds = rules.OfType(SkillsDomain.SkillType).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

        if (directive?.PoolBudgets is Dictionary<string, decimal> hookBudgets)
        {
            foreach ((string pid, decimal b) in hookBudgets)
            {
                if (pools.TryGetValue(pid, out EvaluatedSkillPool? p))
                {
                    p.Budget = Math.Max(0m, b);
                }
                else
                {
                    EvaluatedSkillPool dynamicPool = new() { Id = pid, Budget = Math.Max(0m, b) };
                    pools[pid] = dynamicPool;
                    orderedPools.Add(dynamicPool);
                }
            }
        }

        foreach (EvaluatedSkillPool pool in orderedPools)
        {
            observedPoolBudgets[pool.Id] = pool.Budget;
        }

        if (directive?.StatBonuses is Dictionary<string, decimal> hookStatBonuses)
        {
            foreach ((string rawId, decimal bonus) in hookStatBonuses)
            {
                if (!rules.Stats.ContainsKey(rawId))
                {
                    problems.Add(new ModuleDiagnostic("character.skill-pools", $"creation.step('skills') referenced unknown stat '{rawId}'.", creation.Module, creation.File, "$.skill_pools"));
                    return false;
                }

                character.StatBonuses[rawId] = checked(character.StatBonuses.GetValueOrDefault(rawId) + bonus);
            }
        }

        if (directive?.RankedSkills is Dictionary<string, int> hookRanked)
        {
            foreach ((string rawId, int levels) in hookRanked)
            {
                if (!rankedSkillIds.Contains(rawId))
                {
                    problems.Add(new ModuleDiagnostic("character.skill-pools", $"creation.step('skills') referenced unknown ranked skill '{rawId}'.", creation.Module, creation.File, "$.skill_pools"));
                    return false;
                }

                if (levels > 0)
                {
                    if (character.RankedSkills.TryGetValue(rawId, out RankedSkill? existing))
                    {
                        character.RankedSkills[rawId] = existing with { Level = existing.Level + levels };
                    }
                    else
                    {
                        character.RankedSkills[rawId] = new RankedSkill(levels, 1);
                    }
                }
            }
        }

        if (allocations is null || allocations.Count == 0)
        {
            // R12007-1: Even with zero allocations, reflect unspent alias transfers in exported effective pool budgets.
            foreach (EvaluatedSkillPool pool in orderedPools)
            {
                if (pool.AliasPool is not null && pools.TryGetValue(pool.AliasPool, out EvaluatedSkillPool? targetPool))
                {
                    targetPool.Budget = checked(targetPool.Budget + pool.Budget);
                }
            }

            foreach (EvaluatedSkillPool pool in orderedPools)
            {
                observedPoolBudgets[pool.Id] = pool.Budget;
            }

            return true;
        }

        if (pools.Count == 0)
        {
            problems.Add(new ModuleDiagnostic("character.skill-pools", $"'{creation.QualifiedId}' declares no skill_pools.", creation.Module, creation.File, "$.skill_pools"));
            return false;
        }

        // First validate all direct pool allocations (excluding pools that are alias targets so unspent aliased budgets can flow in first).
        HashSet<string> aliasTargets = orderedPools
            .Where(p => p.AliasPool is not null && pools.ContainsKey(p.AliasPool))
            .Select(p => p.AliasPool!)
            .ToHashSet(StringComparer.Ordinal);

        List<string> validationOrder = allocations.Keys
            .OrderBy(k => aliasTargets.Contains(k) ? 1 : 0)
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();

        Dictionary<string, decimal> totalPerSkill = new(StringComparer.Ordinal);

        // Pass 1: compute direct spends on non-target pools, then roll unspent budget from alias sources into their alias target.
        foreach (EvaluatedSkillPool pool in orderedPools)
        {
            if (pool.AliasPool is not null && pools.TryGetValue(pool.AliasPool, out EvaluatedSkillPool? targetPool))
            {
                decimal directInSource = allocations.TryGetValue(pool.Id, out IReadOnlyDictionary<string, decimal>? srcAlloc)
                    ? srcAlloc.Values.Sum()
                    : 0m;
                if (directInSource <= pool.Budget)
                {
                    decimal unspent = checked(pool.Budget - directInSource);
                    targetPool.Budget = checked(targetPool.Budget + unspent);
                }
            }
        }

        foreach (EvaluatedSkillPool pool in orderedPools)
        {
            observedPoolBudgets[pool.Id] = pool.Budget;
        }

        foreach (string poolId in validationOrder)
        {
            if (!pools.TryGetValue(poolId, out EvaluatedSkillPool? pool))
            {
                problems.Add(new ModuleDiagnostic("character.skill-pools", $"Unknown creation skill pool '{poolId}'.", creation.Module, creation.File, "$.skill_pools"));
                return false;
            }

            IReadOnlyDictionary<string, decimal> skillSpends = allocations[poolId];
            EvaluatedSkillPool? aliasTarget = pool.AliasPool is not null ? pools.GetValueOrDefault(pool.AliasPool) : null;

            foreach ((string rawSkillId, decimal amount) in skillSpends)
            {
                if (amount < 0m)
                {
                    problems.Add(new ModuleDiagnostic("character.skill-pools", $"Skill pool '{poolId}' allocation for '{rawSkillId}' cannot be negative ({amount}).", creation.Module, creation.File, "$.skill_pools"));
                    return false;
                }

                if (amount == 0m)
                {
                    continue;
                }

                // R12007-5: Resolve every skill spend against declared skills or stats before accepting it.
                string? resolvedSkillId = ResolveDeclaredSkillOrStat(rules, rankedSkillIds, rawSkillId);
                if (resolvedSkillId is null)
                {
                    problems.Add(new ModuleDiagnostic("character.skill-pools", $"Unknown skill '{rawSkillId}' in creation skill pool '{poolId}'.", creation.Module, creation.File, "$.skill_pools"));
                    return false;
                }

                bool allowedInPool = pool.AllowedSkills is null || pool.AllowedSkills.Contains(resolvedSkillId) || pool.AllowedSkills.Contains(rawSkillId);
                bool allowedInAlias = aliasTarget is not null && (aliasTarget.AllowedSkills is null || aliasTarget.AllowedSkills.Contains(resolvedSkillId) || aliasTarget.AllowedSkills.Contains(rawSkillId));
                if (!allowedInPool && !allowedInAlias)
                {
                    problems.Add(new ModuleDiagnostic("character.skill-pools", $"Skill '{rawSkillId}' is not eligible in creation skill pool '{poolId}'.", creation.Module, creation.File, "$.skill_pools"));
                    return false;
                }

                decimal nextTotal = checked(totalPerSkill.GetValueOrDefault(resolvedSkillId) + amount);
                if (pool.Cap is decimal poolCap && nextTotal > poolCap)
                {
                    problems.Add(new ModuleDiagnostic("character.skill-pools", $"Skill '{resolvedSkillId}' total creation spend ({nextTotal}) exceeds pool '{poolId}' cap ({poolCap}).", creation.Module, creation.File, "$.skill_pools"));
                    return false;
                }

                pool.Spent = checked(pool.Spent + amount);
                totalPerSkill[resolvedSkillId] = nextTotal;
            }

            if (pool.Spent > pool.Budget)
            {
                problems.Add(new ModuleDiagnostic("character.skill-pools", $"Skill pool '{poolId}' spent {pool.Spent}, exceeding its budget of {pool.Budget}.", creation.Module, creation.File, "$.skill_pools"));
                return false;
            }
        }

        foreach ((string skillId, decimal points) in totalPerSkill)
        {
            if (rankedSkillIds.Contains(skillId) && !rules.Stats.ContainsKey(skillId))
            {
                int addLevels = (int)decimal.Truncate(points);
                if (addLevels > 0)
                {
                    if (character.RankedSkills.TryGetValue(skillId, out RankedSkill? existing))
                    {
                        character.RankedSkills[skillId] = existing with { Level = existing.Level + addLevels };
                    }
                    else
                    {
                        character.RankedSkills[skillId] = new RankedSkill(addLevels, 1);
                    }
                }
            }
            else
            {
                character.StatBonuses[skillId] = checked(character.StatBonuses.GetValueOrDefault(skillId) + points);
            }
        }

        foreach (EvaluatedSkillPool pool in orderedPools)
        {
            observedPoolBudgets[pool.Id] = Math.Max(0m, pool.Budget - pool.Spent);
        }

        return true;
    }

    private static string? ResolveDeclaredSkillOrStat(RuleSet rules, HashSet<string> rankedSkillIds, string rawId)
    {
        string trimmed = rawId.Trim();
        if (rules.Stats.ContainsKey(trimmed) || rankedSkillIds.Contains(trimmed))
        {
            return trimmed;
        }

        int colon = trimmed.IndexOf(':');
        if (colon > 0 && colon + 1 < trimmed.Length)
        {
            string local = trimmed[(colon + 1)..];
            if (rules.Stats.ContainsKey(local) || rankedSkillIds.Contains(local))
            {
                return local;
            }
        }

        return null;
    }

    private sealed class SpellPickSlot
    {
        public required string School { get; init; }

        public int Remaining { get; set; }

        public required HashSet<Definition> Choices { get; init; }
    }

    private static bool ApplyStartingKitsAndSpellPicks(
        RuleSet rules,
        Definition creation,
        Character character,
        IReadOnlyList<Definition> classes,
        IReadOnlyList<string>? spellPicks,
        IReadOnlyList<string>? equipmentPicks,
        string? explicitPortrait,
        DomainContext? hookContext,
        CreationHookState hookState,
        out bool kitGrantedEquipment,
        List<ModuleDiagnostic> problems)
    {
        int equipmentBefore = character.Equipment.Count;
        kitGrantedEquipment = false;
        List<SpellPickSlot> pickSlots = [];
        if (creation.Json.TryGetProperty("starting_kits", out JsonElement kitsEl) && kitsEl.ValueKind == JsonValueKind.Array)
        {
            int ki = 0;
            foreach (JsonElement kitEl in kitsEl.EnumerateArray())
            {
                string kitPath = $"$.starting_kits[{ki}]";
                bool matches = true;

                if (rules.References.TryGetValue((creation, $"{kitPath}.class"), out Definition? kitClass))
                {
                    matches = classes.Contains(kitClass);
                }

                if (matches && rules.References.TryGetValue((creation, $"{kitPath}.race"), out Definition? kitRace))
                {
                    matches = character.Race == kitRace;
                }

                if (matches && kitEl.TryGetProperty("traits", out JsonElement kitTraits) && kitTraits.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty tp in kitTraits.EnumerateObject())
                    {
                        if (!character.Traits.TryGetValue(tp.Name, out string? actual)
                            || !string.Equals(actual, tp.Value.GetString(), StringComparison.OrdinalIgnoreCase))
                        {
                            matches = false;
                            break;
                        }
                    }
                }

                if (matches)
                {
                    if (kitEl.TryGetProperty("equipment", out JsonElement eqEl) && eqEl.ValueKind == JsonValueKind.Array)
                    {
                        for (int i = 0; i < eqEl.GetArrayLength(); i++)
                        {
                            if (!TryReadKitItemCopy(rules, creation, $"{kitPath}.equipment[{i}]", eqEl[i], "character.kit", problems, out ItemCopy? copy)
                                || !TryAddLegalEquipment(rules, character, copy!, "character.kit", problems))
                            {
                                return false;
                            }
                        }
                    }

                    if (kitEl.TryGetProperty("pack", out JsonElement packEl) && packEl.ValueKind == JsonValueKind.Array)
                    {
                        for (int i = 0; i < packEl.GetArrayLength(); i++)
                        {
                            if (!TryReadKitItemCopy(rules, creation, $"{kitPath}.pack[{i}]", packEl[i], "character.kit", problems, out ItemCopy? copy))
                            {
                                return false;
                            }

                            character.Pack.Add(copy!);
                        }
                    }

                    if (kitEl.TryGetProperty("spells", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.Array)
                    {
                        for (int i = 0; i < spEl.GetArrayLength(); i++)
                        {
                            Definition spell = rules.Reference(creation, $"{kitPath}.spells[{i}]");
                            if (!TryAddLegalSpell(rules, character, spell, "character.kit", problems))
                            {
                                return false;
                            }
                        }
                    }

                    if (kitEl.TryGetProperty("spell_picks", out JsonElement picksEl) && picksEl.ValueKind == JsonValueKind.Array)
                    {
                        for (int pi = 0; pi < picksEl.GetArrayLength(); pi++)
                        {
                            JsonElement pickEl = picksEl[pi];
                            string school = pickEl.GetProperty("school").GetString()!;
                            int count = Math.Max(0, pickEl.GetProperty("count").GetInt32());
                            HashSet<Definition> choices = [];
                            JsonElement choicesEl = pickEl.GetProperty("choices");
                            for (int ci = 0; ci < choicesEl.GetArrayLength(); ci++)
                            {
                                choices.Add(rules.Reference(creation, $"{kitPath}.spell_picks[{pi}].choices[{ci}]"));
                            }

                            pickSlots.Add(new SpellPickSlot { School = school, Remaining = count, Choices = choices });
                        }
                    }

                    if (character.Portrait is null
                        && rules.References.TryGetValue((creation, $"{kitPath}.portrait"), out Definition? kitPortrait))
                    {
                        if (PortraitProblem(kitPortrait) is string portraitErr)
                        {
                            problems.Add(new ModuleDiagnostic("character.portrait", portraitErr, creation.Module, creation.File, $"{kitPath}.portrait"));
                            return false;
                        }

                        character.Portrait = kitPortrait;
                    }
                }

                ki++;
            }
        }

        if (!RunCreationStepHook(
            rules, hookContext, "kits", creation, character.Name, character.Race, classes,
            character.Traits, character.Attributes, null, null, null, null, null, spellPicks, equipmentPicks, character,
            hookState, out CreationStepDirective? directive, problems))
        {
            return false;
        }

        if (directive is not null)
        {
            ApplyItemAndSpellAdditions(rules, creation.Module, character, directive.Equipment, directive.Pack, directive.Spells, directive.Portrait, problems);
            if (problems.Count > 0)
            {
                return false;
            }
        }

        kitGrantedEquipment = character.Equipment.Count > equipmentBefore;

        // R12007-8: Require a matching spell-pick slot AND class spell legality for every starting spell pick.
        if (spellPicks is not null && spellPicks.Count > 0)
        {
            foreach (string rawSpell in spellPicks)
            {
                Definition? spell = ResolveByIdOrLocal(rules, DefinitionTypes.Spell, creation.Module, rawSpell);
                if (spell is null)
                {
                    problems.Add(new ModuleDiagnostic("character.spell-picks", $"Unknown starting spell pick '{rawSpell}'.", creation.Module, creation.File, "$.starting_kits"));
                    return false;
                }

                SpellPickSlot? slot = pickSlots.FirstOrDefault(s => s.Remaining > 0 && s.Choices.Contains(spell));
                if (slot is null)
                {
                    problems.Add(new ModuleDiagnostic("character.spell-picks", $"Spell '{spell.QualifiedId}' is not eligible or exceeds the character's starting spell-pick slots.", creation.Module, creation.File, "$.starting_kits"));
                    return false;
                }

                slot.Remaining--;
                if (!TryAddLegalSpell(rules, character, spell, "character.spell-picks", problems))
                {
                    return false;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitPortrait))
        {
            Definition? portrait = ResolveByIdOrLocal(rules, DefinitionTypes.Asset, creation.Module, explicitPortrait!);
            if (portrait is null)
            {
                problems.Add(new ModuleDiagnostic("character.portrait", $"Unknown portrait asset '{explicitPortrait}'."));
                return false;
            }

            if (PortraitProblem(portrait) is string portraitErr)
            {
                problems.Add(new ModuleDiagnostic("character.portrait", portraitErr));
                return false;
            }

            character.Portrait = portrait;
        }

        return problems.Count == 0;
    }

    private static bool ApplyEquipmentPicks(RuleSet rules, Character character, IReadOnlyList<string> equipmentPicks, bool appendToExisting, List<ModuleDiagnostic> problems)
    {
        if (!appendToExisting)
        {
            return SetEquipment(rules, character, equipmentPicks, problems);
        }

        int beforeEq = problems.Count;
        foreach (string rawPick in equipmentPicks)
        {
            if (Find(rules, DefinitionTypes.Item, rawPick, "equipment", problems) is not Definition item)
            {
                continue;
            }

            TryAddLegalEquipment(rules, character, item, "character.equipment", problems);
        }

        return problems.Count == beforeEq;
    }

    private static bool TryAddLegalEquipment(RuleSet rules, Character character, Definition item, string ruleCode, List<ModuleDiagnostic> problems)
    {
        return TryAddLegalEquipment(rules, character, ItemCopy.Default(item), ruleCode, problems);
    }

    private static bool TryAddLegalEquipment(RuleSet rules, Character character, ItemCopy copy, string ruleCode, List<ModuleDiagnostic> problems)
    {
        if (EquipmentProblem(rules, character, copy) is string refused)
        {
            problems.Add(new ModuleDiagnostic(ruleCode, refused, copy.Item.Module, copy.Item.File, "$.equipment"));
            return false;
        }

        character.Equipment.Add(copy);
        return true;
    }

    private static bool TryReadKitItemCopy(
        RuleSet rules,
        Definition owner,
        string path,
        JsonElement entry,
        string ruleCode,
        List<ModuleDiagnostic> problems,
        out ItemCopy? copy)
    {
        if (entry.ValueKind == JsonValueKind.String)
        {
            Definition item = rules.Reference(owner, path);
            copy = ItemCopy.Default(item);
            return true;
        }

        if (entry.ValueKind == JsonValueKind.Object)
        {
            Definition item = rules.Reference(owner, $"{path}.item");
            return TryBuildItemCopyWithState(rules, item, entry, owner.Module, owner.File, path, ruleCode, problems, out copy);
        }

        problems.Add(new ModuleDiagnostic(ruleCode, $"Starting kit item entry must be an item reference or {{ item, name?, unknown_name?, cost?, weight?, level?, charges?, count?, identified?, cursed?, state?, props?, spells? }} object.", owner.Module, owner.File, path));
        copy = null;
        return false;
    }

    private static bool TryBuildItemCopyWithState(
        RuleSet rules,
        Definition item,
        JsonElement entry,
        string? module,
        string? file,
        string path,
        string ruleCode,
        List<ModuleDiagnostic> problems,
        out ItemCopy? copy)
    {
        int before = problems.Count;
        string? customUnknownName = entry.TryGetProperty("unknown_name", out JsonElement unkEl) && unkEl.ValueKind == JsonValueKind.String
            ? unkEl.GetString()
            : null;
        copy = ItemStates.ReadEntry(
            item,
            entry,
            path,
            (errPath, message) => problems.Add(new ModuleDiagnostic(ruleCode, message, module, file, errPath)),
            enforceStackBounds: true,
            customUnknownName: customUnknownName);
        if (entry.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
        {
            copy = copy.WithName(nameEl.GetString());
        }

        if (entry.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind == JsonValueKind.Number && costEl.TryGetDecimal(out decimal parsedCost))
        {
            if (parsedCost < 0m)
            {
                problems.Add(new ModuleDiagnostic(ruleCode, "Item entry cost must be nonnegative.", module, file, $"{path}.cost"));
            }
            else
            {
                copy = copy.WithCost(parsedCost);
            }
        }

        if (entry.TryGetProperty("weight", out JsonElement weightEl) && weightEl.ValueKind == JsonValueKind.Number && weightEl.TryGetDecimal(out decimal parsedWeight))
        {
            if (parsedWeight < 0m)
            {
                problems.Add(new ModuleDiagnostic(ruleCode, "Item entry weight must be nonnegative.", module, file, $"{path}.weight"));
            }
            else
            {
                copy = copy.WithWeight(parsedWeight);
            }
        }

        if (entry.TryGetProperty("props", out JsonElement propsEl) && propsEl.ValueKind == JsonValueKind.Object)
        {
            Dictionary<string, Value> props = new(StringComparer.Ordinal);
            foreach (JsonProperty prop in propsEl.EnumerateObject())
            {
                if (ItemStates.ReadScalar(prop.Value) is Value scalar)
                {
                    props[prop.Name] = scalar;
                }
                else
                {
                    problems.Add(new ModuleDiagnostic(ruleCode, $"Property '{prop.Name}' must be a number, boolean, or string.", module, file, $"{path}.props.{prop.Name}"));
                }
            }

            if (props.Count > 0)
            {
                copy = copy.WithProps(props);
            }
        }

        if (entry.TryGetProperty("spells", out JsonElement spellsEl) && spellsEl.ValueKind == JsonValueKind.Array)
        {
            List<string> spellIds = [];
            int si = 0;
            foreach (JsonElement sEl in spellsEl.EnumerateArray())
            {
                if (sEl.ValueKind == JsonValueKind.String && ResolveByIdOrLocal(rules, DefinitionTypes.Spell, module ?? item.Module, sEl.GetString()!) is Definition spell)
                {
                    spellIds.Add(spell.QualifiedId);
                }
                else
                {
                    problems.Add(new ModuleDiagnostic(ruleCode, $"Unknown spell in item entry spells[{si}].", module, file, $"{path}.spells[{si}]"));
                }

                si++;
            }

            copy = copy.WithSpells(spellIds);
        }

        return problems.Count == before;
    }

    private static bool TryAddLegalSpell(RuleSet rules, Character character, Definition spell, string ruleCode, List<ModuleDiagnostic> problems)
    {
        bool allowRetained = CharacterMutations.AllowsRetainedSpells(rules) || character.RetainedSpells;
        if (!allowRetained && SpellProblem(rules, character, spell) is string refused)
        {
            problems.Add(new ModuleDiagnostic(ruleCode, refused));
            return false;
        }

        if (!character.Spells.Contains(spell))
        {
            character.Spells.Add(spell);
        }

        return true;
    }

    private static bool RunCreationStepHook(
        RuleSet rules,
        DomainContext? hookContext,
        string stage,
        Definition creation,
        string name,
        Definition? race,
        IReadOnlyList<Definition> classes,
        IReadOnlyDictionary<string, string> traits,
        IReadOnlyDictionary<string, decimal> attributes,
        decimal? bonusBudget,
        int? bonusCap,
        IReadOnlyDictionary<string, decimal>? bonusAllocations,
        IReadOnlyDictionary<string, decimal>? poolBudgets,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>>? poolAllocations,
        IReadOnlyList<string>? spellPicks,
        IReadOnlyList<string>? equipmentPicks,
        Character? character,
        CreationHookState hookState,
        out CreationStepDirective? directive,
        List<ModuleDiagnostic> problems)
    {
        directive = null;
        if (hookContext is null)
        {
            return true;
        }

        IReadOnlyDictionary<string, SortedDictionary<string, decimal>> currentMaps =
            hookState.FlushedToCharacter && character is not null ? character.Maps : hookState.PendingMaps;
        IReadOnlyDictionary<string, SortedSet<int>> currentBitsets =
            hookState.FlushedToCharacter && character is not null ? character.Bitsets : hookState.PendingBitsets;
        string[] classIds = classes.Select(c => c.QualifiedId).ToArray();
        int? currentAge = character is not null && (character.Age > 0 || hookState.Age is not null)
            ? character.Age
            : hookState.Age;

        JsonObject draft = new()
        {
            ["classes"] = new JsonArray(classIds.Select(id => (JsonNode)id).ToArray()),
            ["age"] = currentAge,
            ["traits"] = DictToJson(traits),
            ["attributes"] = DecDictToJson(attributes),
            ["bonus_budget"] = bonusBudget,
            ["bonus_cap"] = bonusCap,
            ["bonus_allocations"] = bonusAllocations is not null ? DecDictToJson(bonusAllocations) : new JsonObject(),
            ["pool_budgets"] = poolBudgets is not null ? DecDictToJson(poolBudgets) : new JsonObject(),
            ["pool_allocations"] = PoolAllocationsToJson(poolAllocations),
            ["spell_picks"] = spellPicks is not null ? new JsonArray(spellPicks.Select(s => (JsonNode)s).ToArray()) : new JsonArray(),
            ["equipment_picks"] = equipmentPicks is not null ? new JsonArray(equipmentPicks.Select(e => (JsonNode)e).ToArray()) : new JsonArray(),
            ["equipment"] = character is not null ? new JsonArray(character.Equipment.Copies.Select(c => (JsonNode)c.Item.QualifiedId).ToArray()) : new JsonArray(),
            ["pack"] = character is not null ? new JsonArray(character.Pack.Copies.Select(c => (JsonNode)c.Item.QualifiedId).ToArray()) : new JsonArray(),
            ["equipment_items"] = character is not null ? ItemCopiesToJson(character.Equipment.Copies) : new JsonArray(),
            ["pack_items"] = character is not null ? ItemCopiesToJson(character.Pack.Copies) : new JsonArray(),
            ["spells"] = character is not null ? new JsonArray(character.Spells.Select(s => (JsonNode)s.QualifiedId).ToArray()) : new JsonArray(),
            ["portrait"] = character?.Portrait?.QualifiedId,
            ["context"] = CloneNodeDictToJson(hookState.Context),
            ["stage_choices"] = CloneNodeDictToJson(hookState.StageChoices),
            ["maps"] = MapsToJson(currentMaps),
            ["bitsets"] = BitsetsToJson(currentBitsets),
        };

        CreationStepQuery query = new(
            stage,
            creation.QualifiedId,
            name,
            race?.QualifiedId ?? "",
            classIds.Length > 0 ? classIds[0] : "",
            classIds,
            ToJsonElement(draft));

        int factsBefore = hookContext.Facts.Count;
        bool claimed = rules.Domains.TryAsk(RpgHooks.CreationStep, hookContext, query, out CreationStepAnswer? answer);
        List<ScriptFailedFact> scriptFailures = hookContext.Facts.Skip(factsBefore).OfType<ScriptFailedFact>().ToList();
        if (scriptFailures.Count > 0)
        {
            foreach (ScriptFailedFact sf in scriptFailures)
            {
                problems.Add(new ModuleDiagnostic("character.creation-hook", $"{sf.Call} ('{stage}'): {sf.Reason}", Module: sf.Module));
            }

            return false;
        }

        if (!claimed)
        {
            return true;
        }

        if (answer is null)
        {
            problems.Add(new ModuleDiagnostic("character.creation-hook", $"creation.step ('{stage}') failed during script execution."));
            return false;
        }

        if (answer.Response is not JsonElement root)
        {
            return true;
        }

        // R12007-1: Capture hook-published `choices` BEFORE checking `error`, so callers receive
        // choice metadata even when the hook refuses pending an item/option selection.
        JsonNode? parsedChoices = root.TryGetProperty("choices", out JsonElement choicesEl) && choicesEl.ValueKind != JsonValueKind.Null
            ? JsonNode.Parse(choicesEl.GetRawText())
            : null;
        if (parsedChoices is not null)
        {
            hookState.StageChoices[stage] = parsedChoices;
        }

        if (root.TryGetProperty("error", out JsonElement errEl) && errEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(errEl.GetString()))
        {
            problems.Add(new ModuleDiagnostic("character.creation-hook", errEl.GetString()!));
            return false;
        }

        if (root.TryGetProperty("age", out JsonElement ageEl) && ageEl.ValueKind != JsonValueKind.Null)
        {
            if (ageEl.ValueKind != JsonValueKind.Number || !ageEl.TryGetInt32(out int parsedAge) || parsedAge < 0)
            {
                problems.Add(new ModuleDiagnostic("character.creation-hook", $"creation.step ('{stage}') age must be a nonnegative whole number."));
                return false;
            }

            hookState.Age = parsedAge;
            if (character is not null)
            {
                character.Age = parsedAge;
            }
        }

        if (root.TryGetProperty("context", out JsonElement ctxEl) && ctxEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in ctxEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Null)
                {
                    hookState.Context.Remove(prop.Name);
                }
                else
                {
                    hookState.Context[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
                }
            }
        }

        Dictionary<string, SortedDictionary<string, decimal>> targetMaps =
            hookState.FlushedToCharacter && character is not null ? character.Maps : hookState.PendingMaps;
        Dictionary<string, SortedSet<int>> targetBitsets =
            hookState.FlushedToCharacter && character is not null ? character.Bitsets : hookState.PendingBitsets;

        if (!MergeMapsProperty(root, targetMaps, "character.creation-hook", $"creation.step ('{stage}')", problems)
            || !MergeBitsetsProperty(root, targetBitsets, "character.creation-hook", $"creation.step ('{stage}')", problems))
        {
            return false;
        }

        directive = new CreationStepDirective(
            Attributes: ReadDecMap(root, "attributes"),
            Traits: ReadStringMap(root, "traits"),
            BonusBudget: root.TryGetProperty("bonus_budget", out JsonElement bbEl) && bbEl.ValueKind == JsonValueKind.Number && bbEl.TryGetDecimal(out decimal bb) ? bb : null,
            BonusCap: root.TryGetProperty("bonus_cap", out JsonElement bcEl) && bcEl.ValueKind == JsonValueKind.Number && bcEl.TryGetInt32(out int bc) ? bc : null,
            AutoSpend: ReadDecMap(root, "auto_spend"),
            PoolBudgets: ReadDecMap(root, "pool_budgets"),
            StatBonuses: ReadDecMap(root, "stat_bonuses"),
            RankedSkills: ReadIntMap(root, "ranked_skills"),
            Choices: parsedChoices,
            Equipment: ReadItemGrantList(root, "equipment", "character.creation-hook", $"creation.step ('{stage}')", problems),
            Pack: ReadItemGrantList(root, "pack", "character.creation-hook", $"creation.step ('{stage}')", problems),
            Spells: ReadStringList(root, "spells"),
            Portrait: root.TryGetProperty("portrait", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null);

        return problems.Count == 0;
    }

    private static void FlushPendingMapsAndBitsets(CreationHookState hookState, Character character)
    {
        foreach ((string mapName, SortedDictionary<string, decimal> entries) in hookState.PendingMaps)
        {
            if (!character.Maps.TryGetValue(mapName, out SortedDictionary<string, decimal>? target))
            {
                target = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
                character.Maps[mapName] = target;
            }

            foreach ((string key, decimal val) in entries)
            {
                target[key] = val;
            }
        }

        foreach ((string bitsetName, SortedSet<int> bits) in hookState.PendingBitsets)
        {
            if (!character.Bitsets.TryGetValue(bitsetName, out SortedSet<int>? target))
            {
                target = [];
                character.Bitsets[bitsetName] = target;
            }

            foreach (int bit in bits)
            {
                target.Add(bit);
            }
        }

        hookState.PendingMaps.Clear();
        hookState.PendingBitsets.Clear();
        hookState.FlushedToCharacter = true;
    }

    private static bool RunCreationFinalizeHook(
        RuleSet rules,
        Definition creation,
        Character character,
        DomainContext? hookContext,
        CreationHookState hookState,
        List<ModuleDiagnostic> problems)
    {
        if (hookContext is null || !rules.Domains.HasHookHandlers(RpgHooks.CreationFinalize, rules.Scripts))
        {
            return true;
        }

        string[] classIds = character.ClassLevels().Keys.Select(c => c.QualifiedId).ToArray();
        JsonObject summary = new()
        {
            ["name"] = character.Name,
            ["race"] = character.Race?.QualifiedId,
            ["class_id"] = character.Class?.QualifiedId,
            ["classes"] = new JsonArray(classIds.Select(id => (JsonNode)id).ToArray()),
            ["age"] = character.Age,
            ["traits"] = DictToJson(character.Traits),
            ["attributes"] = DecDictToJson(character.Attributes),
            ["stat_bonuses"] = DecDictToJson(character.StatBonuses),
            ["ranked_skills"] = RankedSkillsToJson(character.RankedSkills),
            ["tracks"] = TracksToJson(rules, character),
            ["pools"] = PoolsToJson(character.Pools),
            ["balances"] = DecDictToJson(character.Balances),
            ["tags"] = new JsonArray(character.Tags.Order(StringComparer.Ordinal).Select(t => (JsonNode)t).ToArray()),
            ["spells"] = new JsonArray(character.Spells.Select(s => (JsonNode)s.QualifiedId).ToArray()),
            ["equipment"] = new JsonArray(character.Equipment.Copies.Select(c => (JsonNode)c.Item.QualifiedId).ToArray()),
            ["pack"] = new JsonArray(character.Pack.Copies.Select(c => (JsonNode)c.Item.QualifiedId).ToArray()),
            ["equipment_items"] = ItemCopiesToJson(character.Equipment.Copies),
            ["pack_items"] = ItemCopiesToJson(character.Pack.Copies),
            ["portrait"] = character.Portrait?.QualifiedId,
            ["context"] = CloneNodeDictToJson(hookState.Context),
            ["stage_choices"] = CloneNodeDictToJson(hookState.StageChoices),
            ["maps"] = MapsToJson(character.Maps),
            ["bitsets"] = BitsetsToJson(character.Bitsets),
        };

        CreationFinalizeQuery query = new(
            creation.QualifiedId,
            character.Name,
            character.Race?.QualifiedId ?? "",
            character.Class?.QualifiedId ?? "",
            classIds,
            ToJsonElement(summary));

        int factsBefore = hookContext.Facts.Count;
        bool claimed = rules.Domains.TryAsk(RpgHooks.CreationFinalize, hookContext, query, out CreationFinalizeAnswer? answer);
        List<ScriptFailedFact> scriptFailures = hookContext.Facts.Skip(factsBefore).OfType<ScriptFailedFact>().ToList();
        if (scriptFailures.Count > 0)
        {
            foreach (ScriptFailedFact sf in scriptFailures)
            {
                problems.Add(new ModuleDiagnostic("character.creation-finalize", $"{sf.Call}: {sf.Reason}", Module: sf.Module));
            }

            return false;
        }

        if (!claimed)
        {
            return true;
        }

        if (answer is null)
        {
            problems.Add(new ModuleDiagnostic("character.creation-finalize", "creation.finalize failed during script execution."));
            return false;
        }

        if (answer.Response is not JsonElement root)
        {
            return true;
        }

        if (root.TryGetProperty("error", out JsonElement errEl) && errEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(errEl.GetString()))
        {
            problems.Add(new ModuleDiagnostic("character.creation-finalize", errEl.GetString()!));
            return false;
        }

        if (root.TryGetProperty("age", out JsonElement ageEl) && ageEl.ValueKind != JsonValueKind.Null)
        {
            if (ageEl.ValueKind != JsonValueKind.Number || !ageEl.TryGetInt32(out int parsedAge) || parsedAge < 0)
            {
                problems.Add(new ModuleDiagnostic("character.creation-finalize", "creation.finalize age must be a nonnegative whole number."));
                return false;
            }

            character.Age = parsedAge;
        }

        if (ReadDecMap(root, "attributes") is Dictionary<string, decimal> attrOverrides)
        {
            foreach ((string k, decimal v) in attrOverrides)
            {
                if (character.Attributes.ContainsKey(k))
                {
                    character.Attributes[k] = v;
                }
            }
        }

        if (ReadDecMap(root, "stat_bonuses") is Dictionary<string, decimal> bonusOverrides)
        {
            foreach ((string k, decimal v) in bonusOverrides)
            {
                if (!rules.Stats.ContainsKey(k))
                {
                    problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize referenced unknown stat '{k}'."));
                    return false;
                }

                character.StatBonuses[k] = v;
            }
        }

        if (ReadStringMap(root, "traits") is Dictionary<string, string> traitOverrides)
        {
            foreach ((string k, string v) in traitOverrides)
            {
                character.Traits[k] = v;
            }
        }

        if (ReadStringList(root, "tags") is List<string> tagList)
        {
            foreach (string tag in tagList)
            {
                character.Tags.Add(tag);
            }
        }

        if (ReadDecMap(root, "balances") is Dictionary<string, decimal> balOverrides)
        {
            foreach ((string k, decimal v) in balOverrides)
            {
                character.Balances[k] = v;
            }
        }

        // Order of application:
        // 1. Maps/bitsets, equipment, pack, and portrait first so any newly equipped item modifiers
        //    are live when computing effective track maxima (R12018-6).
        // 2. Pools and tracks before spells so spells validated against newly seeded tracks/pools succeed (R12018-3).
        if (!MergeMapsProperty(root, character.Maps, "character.creation-finalize", "creation.finalize", problems)
            || !MergeBitsetsProperty(root, character.Bitsets, "character.creation-finalize", "creation.finalize", problems))
        {
            return false;
        }

        List<CreationItemGrant>? finalizeEquip = ReadItemGrantList(root, "equipment", "character.creation-finalize", "creation.finalize", problems);
        List<CreationItemGrant>? finalizePack = ReadItemGrantList(root, "pack", "character.creation-finalize", "creation.finalize", problems);
        if (problems.Count > 0)
        {
            return false;
        }

        ApplyItemAndSpellAdditions(
            rules,
            creation.Module,
            character,
            finalizeEquip,
            finalizePack,
            spells: null,
            root.TryGetProperty("portrait", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null,
            problems);
        if (problems.Count > 0)
        {
            return false;
        }

        if (!ApplyFinalizePools(root, character, problems)
            || !ApplyFinalizeTracks(rules, root, character, problems))
        {
            return false;
        }

        ApplyItemAndSpellAdditions(
            rules,
            creation.Module,
            character,
            equipment: null,
            pack: null,
            ReadStringList(root, "spells"),
            portrait: null,
            problems);

        return problems.Count == 0;
    }

    private static JsonElement ToJsonElement(JsonNode node)
    {
        using JsonDocument doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static void ApplyStepAttributeAndTraitOverrides(
        CreationStepDirective? directive,
        Dictionary<string, decimal> scores,
        Dictionary<string, string> resolvedTraits)
    {
        if (directive?.Attributes is Dictionary<string, decimal> attrOv)
        {
            foreach ((string k, decimal v) in attrOv)
            {
                if (scores.ContainsKey(k))
                {
                    scores[k] = v;
                }
            }
        }

        if (directive?.Traits is Dictionary<string, string> traitOv)
        {
            foreach ((string k, string v) in traitOv)
            {
                resolvedTraits[k] = v;
            }
        }
    }

    private static void ApplyItemAndSpellAdditions(
        RuleSet rules,
        string defaultModule,
        Character character,
        IReadOnlyList<CreationItemGrant>? equipment,
        IReadOnlyList<CreationItemGrant>? pack,
        IReadOnlyList<string>? spells,
        string? portrait,
        List<ModuleDiagnostic> problems)
    {
        if (equipment is not null)
        {
            foreach (CreationItemGrant grant in equipment)
            {
                Definition? item = ResolveByIdOrLocal(rules, DefinitionTypes.Item, defaultModule, grant.ItemId);
                if (item is null)
                {
                    problems.Add(new ModuleDiagnostic("character.kit", $"Creation hook referenced unknown equipment item '{grant.ItemId}'."));
                }
                else
                {
                    ItemCopy copy = BuildGrantCopy(rules, defaultModule, item, grant, "character.kit", "$.equipment", problems);
                    TryAddLegalEquipment(rules, character, copy, "character.kit", problems);
                }
            }
        }

        if (pack is not null)
        {
            foreach (CreationItemGrant grant in pack)
            {
                Definition? item = ResolveByIdOrLocal(rules, DefinitionTypes.Item, defaultModule, grant.ItemId);
                if (item is null)
                {
                    problems.Add(new ModuleDiagnostic("character.kit", $"Creation hook referenced unknown pack item '{grant.ItemId}'."));
                }
                else
                {
                    ItemCopy copy = BuildGrantCopy(rules, defaultModule, item, grant, "character.kit", "$.pack", problems);
                    character.Pack.Add(copy);
                }
            }
        }

        if (spells is not null)
        {
            foreach (string rawSpell in spells)
            {
                Definition? spell = ResolveByIdOrLocal(rules, DefinitionTypes.Spell, defaultModule, rawSpell);
                if (spell is null)
                {
                    problems.Add(new ModuleDiagnostic("character.kit", $"Creation hook referenced unknown spell '{rawSpell}'."));
                }
                else
                {
                    TryAddLegalSpell(rules, character, spell, "character.kit", problems);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(portrait))
        {
            Definition? asset = ResolveByIdOrLocal(rules, DefinitionTypes.Asset, defaultModule, portrait!);
            if (asset is null)
            {
                problems.Add(new ModuleDiagnostic("character.kit", $"Creation hook referenced unknown portrait asset '{portrait}'."));
            }
            else if (PortraitProblem(asset) is string portraitErr)
            {
                problems.Add(new ModuleDiagnostic("character.kit", portraitErr));
            }
            else
            {
                character.Portrait = asset;
            }
        }
    }

    private static Definition? ResolveByIdOrLocal(RuleSet rules, DefinitionType type, string defaultModule, string rawId)
    {
        string trimmed = rawId.Trim();
        if (rules.Find(type, trimmed, out _) is Definition exact)
        {
            return exact;
        }

        if (!trimmed.Contains(':') && rules.Find(type, $"{defaultModule}:{trimmed}", out _) is Definition qualified)
        {
            return qualified;
        }

        return rules.OfType(type).FirstOrDefault(d => string.Equals(d.Id, trimmed, StringComparison.Ordinal));
    }

    private static Creature BuildDraftCreature(
        Definition? race,
        IReadOnlyList<Definition> classes,
        IReadOnlyDictionary<string, decimal> scores,
        IReadOnlyDictionary<string, string> traits,
        int age = 0)
    {
        Creature creature = new("self")
        {
            Race = race,
            Class = classes.FirstOrDefault(),
            Level = 1,
            Age = age,
        };
        foreach (Definition cls in classes)
        {
            creature.ClassLevels[cls] = 1;
        }

        foreach ((string k, decimal v) in scores)
        {
            creature.Values[k] = v;
        }

        foreach ((string k, string v) in traits)
        {
            creature.Traits[k] = v;
        }

        return creature;
    }

    private static JsonObject TracksToJson(RuleSet rules, Character character)
    {
        // Use a read-only Evaluator (no creation dice) so snapshot construction never consumes RNG
        // and tolerates track max formulas that cannot yet be evaluated before finalize runs (R12018-2 / R12018-5).
        Evaluator readOnlyEvaluator = new(rules, null);
        Creature creature = character.ToCreature();
        JsonObject obj = [];
        foreach (Definition track in rules.Tracks.Values.OrderBy(t => t.Id, StringComparer.Ordinal))
        {
            decimal? current = character.Tracks.TryGetValue(track.Id, out TrackValue? tv) ? tv.Current : null;
            decimal? baseMax = tv?.Max;
            decimal? effectiveMax;
            try
            {
                effectiveMax = readOnlyEvaluator.KnownTrackMax(creature, track);
            }
            catch (Exception ex) when (ex is RuleFailure or ExpressionException or DivideByZeroException or OverflowException)
            {
                effectiveMax = baseMax;
            }

            obj[track.Id] = new JsonObject
            {
                ["current"] = current,
                ["max"] = effectiveMax,
                ["base_max"] = baseMax,
            };
        }

        return obj;
    }

    private static JsonObject PoolsToJson(IReadOnlyDictionary<string, Combat.ResourcePoolValue> pools)
    {
        JsonObject obj = [];
        foreach ((string poolId, Combat.ResourcePoolValue value) in pools.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            obj[poolId] = new JsonObject
            {
                ["current"] = value.Current,
                ["max"] = value.Max,
            };
        }

        return obj;
    }

    private static bool ApplyFinalizePools(JsonElement root, Character character, List<ModuleDiagnostic> problems)
    {
        if (!root.TryGetProperty("pools", out JsonElement poolsEl) || poolsEl.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (poolsEl.ValueKind != JsonValueKind.Object)
        {
            problems.Add(new ModuleDiagnostic("character.creation-finalize", "creation.finalize 'pools' must be a JSON object."));
            return false;
        }

        foreach (JsonProperty prop in poolsEl.EnumerateObject())
        {
            string poolId = prop.Name.Trim();
            if (string.IsNullOrWhiteSpace(poolId))
            {
                problems.Add(new ModuleDiagnostic("character.creation-finalize", "creation.finalize 'pools' keys must be non-empty pool identifiers."));
                return false;
            }

            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out decimal both))
            {
                decimal clamped = Math.Max(0m, both);
                character.Pools[poolId] = new Combat.ResourcePoolValue { Current = clamped, Max = clamped };
                continue;
            }

            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize pool '{poolId}' must be a number or an object {{ current?, max?, clamp? }}."));
                return false;
            }

            decimal? current = null;
            decimal? max = null;
            bool clamp = true;
            if (prop.Value.TryGetProperty("current", out JsonElement curEl) && curEl.ValueKind != JsonValueKind.Null)
            {
                if (curEl.ValueKind != JsonValueKind.Number || !curEl.TryGetDecimal(out decimal c))
                {
                    problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize pool '{poolId}'.current must be a number."));
                    return false;
                }

                current = Math.Max(0m, c);
            }

            if (prop.Value.TryGetProperty("max", out JsonElement maxEl) && maxEl.ValueKind != JsonValueKind.Null)
            {
                if (maxEl.ValueKind != JsonValueKind.Number || !maxEl.TryGetDecimal(out decimal m))
                {
                    problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize pool '{poolId}'.max must be a number."));
                    return false;
                }

                max = Math.Max(0m, m);
            }

            if (prop.Value.TryGetProperty("clamp", out JsonElement clampEl) && clampEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                clamp = clampEl.GetBoolean();
            }

            if (current is null && max is null)
            {
                problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize pool '{poolId}' must specify at least 'current' or 'max'."));
                return false;
            }

            Combat.ResourcePoolValue? existing = character.Pools.GetValueOrDefault(poolId);
            decimal newMax = max ?? (existing is not null ? existing.Max : current!.Value);
            decimal newCurrent = current ?? (existing is not null ? existing.Current : newMax);
            if (clamp && newCurrent > newMax)
            {
                newCurrent = newMax;
            }

            character.Pools[poolId] = new Combat.ResourcePoolValue { Current = newCurrent, Max = newMax };
        }

        return true;
    }

    private static bool ApplyFinalizeTracks(RuleSet rules, JsonElement root, Character character, List<ModuleDiagnostic> problems)
    {
        if (!root.TryGetProperty("tracks", out JsonElement tracksEl) || tracksEl.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (tracksEl.ValueKind != JsonValueKind.Object)
        {
            problems.Add(new ModuleDiagnostic("character.creation-finalize", "creation.finalize 'tracks' must be a JSON object."));
            return false;
        }

        Evaluator readOnlyEvaluator = new(rules, null);
        Creature creature = character.ToCreature();
        foreach (JsonProperty prop in tracksEl.EnumerateObject())
        {
            string trackId = prop.Name.Trim();
            if (!rules.Tracks.TryGetValue(trackId, out Definition? trackDef))
            {
                problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize referenced unknown track '{trackId}'."));
                return false;
            }

            TrackValue tv = character.Tracks.TryGetValue(trackId, out TrackValue? existing)
                ? existing
                : new TrackValue();

            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out decimal direct))
            {
                tv.Current = direct;
                character.Tracks[trackId] = tv;
                continue;
            }

            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize track '{trackId}' must be a number or an object {{ current?, max?, base_max? }}."));
                return false;
            }

            decimal? current = null;
            decimal? max = null;
            decimal? baseMax = null;
            if (prop.Value.TryGetProperty("current", out JsonElement curEl) && curEl.ValueKind != JsonValueKind.Null)
            {
                if (curEl.ValueKind != JsonValueKind.Number || !curEl.TryGetDecimal(out decimal c))
                {
                    problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize track '{trackId}'.current must be a number."));
                    return false;
                }

                current = c;
            }

            if (prop.Value.TryGetProperty("max", out JsonElement maxEl) && maxEl.ValueKind != JsonValueKind.Null)
            {
                if (maxEl.ValueKind != JsonValueKind.Number || !maxEl.TryGetDecimal(out decimal m))
                {
                    problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize track '{trackId}'.max must be a number."));
                    return false;
                }

                max = m;
            }

            if (prop.Value.TryGetProperty("base_max", out JsonElement baseMaxEl) && baseMaxEl.ValueKind != JsonValueKind.Null)
            {
                if (baseMaxEl.ValueKind != JsonValueKind.Number || !baseMaxEl.TryGetDecimal(out decimal bm))
                {
                    problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize track '{trackId}'.base_max must be a number."));
                    return false;
                }

                baseMax = bm;
            }

            if (current is null && max is null && baseMax is null)
            {
                problems.Add(new ModuleDiagnostic("character.creation-finalize", $"creation.finalize track '{trackId}' must specify at least 'current', 'max', or 'base_max'."));
                return false;
            }

            if (baseMax.HasValue)
            {
                tv.Max = baseMax.Value;
            }
            else if (max.HasValue)
            {
                // `max` specifies the effective maximum used in play; subtract existing level/modifier bonus
                // so TrackMax(creature, track) resolves to `max` instead of double-counting modifiers (R12018-5).
                decimal bonus = 0m;
                try
                {
                    bonus = readOnlyEvaluator.TrackMaxBonus(creature, trackDef);
                }
                catch (Exception ex) when (ex is RuleFailure or ExpressionException or DivideByZeroException or OverflowException)
                {
                    bonus = 0m;
                }

                tv.Max = checked(max.Value - bonus);
            }

            if (current.HasValue)
            {
                tv.Current = current.Value;
            }
            else if (max.HasValue && tv.Current is null)
            {
                tv.Current = max.Value;
            }
            else if (baseMax.HasValue && tv.Current is null)
            {
                tv.Current = baseMax.Value;
            }

            character.Tracks[trackId] = tv;
        }

        return true;
    }

    private static JsonObject CloneNodeDictToJson(IReadOnlyDictionary<string, JsonNode?> dict)
    {
        JsonObject obj = [];
        foreach ((string k, JsonNode? v) in dict.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            obj[k] = v?.DeepClone();
        }

        return obj;
    }

    private static JsonObject MapsToJson(IReadOnlyDictionary<string, SortedDictionary<string, decimal>> maps)
    {
        JsonObject obj = [];
        foreach ((string mapName, SortedDictionary<string, decimal> entries) in maps.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            obj[mapName] = DecDictToJson(entries);
        }

        return obj;
    }

    private static JsonObject BitsetsToJson(IReadOnlyDictionary<string, SortedSet<int>> bitsets)
    {
        JsonObject obj = [];
        foreach ((string bitsetName, SortedSet<int> bits) in bitsets.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            obj[bitsetName] = new JsonArray(bits.Select(b => (JsonNode)b).ToArray());
        }

        return obj;
    }

    private static bool MergeMapsProperty(
        JsonElement root,
        Dictionary<string, SortedDictionary<string, decimal>> destination,
        string ruleCode,
        string hookLabel,
        List<ModuleDiagnostic> problems)
    {
        // Preserve existing optional hook behavior: non-object values (e.g. `maps: cond && obj` evaluating to false) are ignored.
        if (!root.TryGetProperty("maps", out JsonElement mapsEl) || mapsEl.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        foreach (JsonProperty mapProp in mapsEl.EnumerateObject())
        {
            if (mapProp.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!destination.TryGetValue(mapProp.Name, out SortedDictionary<string, decimal>? map))
            {
                map = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
                destination[mapProp.Name] = map;
            }

            foreach (JsonProperty entry in mapProp.Value.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDecimal(out decimal val))
                {
                    map[entry.Name] = val;
                }
            }
        }

        return true;
    }

    private static bool MergeBitsetsProperty(
        JsonElement root,
        Dictionary<string, SortedSet<int>> destination,
        string ruleCode,
        string hookLabel,
        List<ModuleDiagnostic> problems)
    {
        // Preserve existing optional hook behavior: non-object values (e.g. `bitsets: cond && bits` evaluating to false) are ignored.
        if (!root.TryGetProperty("bitsets", out JsonElement bitsEl) || bitsEl.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        foreach (JsonProperty bitProp in bitsEl.EnumerateObject())
        {
            if (bitProp.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            if (!destination.TryGetValue(bitProp.Name, out SortedSet<int>? set))
            {
                set = [];
                destination[bitProp.Name] = set;
            }

            foreach (JsonElement idxEl in bitProp.Value.EnumerateArray())
            {
                if (idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out int bit) && bit >= 0)
                {
                    set.Add(bit);
                }
            }
        }

        return true;
    }

    private static JsonObject DictToJson(IReadOnlyDictionary<string, string> dict)
    {
        JsonObject obj = [];
        foreach ((string k, string v) in dict.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            obj[k] = v;
        }

        return obj;
    }

    private static JsonObject DecDictToJson(IReadOnlyDictionary<string, decimal> dict)
    {
        JsonObject obj = [];
        foreach ((string k, decimal v) in dict.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            obj[k] = v;
        }

        return obj;
    }

    private static JsonObject RankedSkillsToJson(IReadOnlyDictionary<string, RankedSkill> skills)
    {
        JsonObject obj = [];
        foreach ((string k, RankedSkill v) in skills.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            obj[k] = new JsonObject { ["level"] = v.Level, ["tier"] = v.Tier };
        }

        return obj;
    }

    private static JsonObject PoolAllocationsToJson(IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>>? allocs)
    {
        JsonObject obj = [];
        if (allocs is null)
        {
            return obj;
        }

        foreach ((string poolId, IReadOnlyDictionary<string, decimal> spends) in allocs.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            obj[poolId] = DecDictToJson(spends);
        }

        return obj;
    }

    internal static Dictionary<string, decimal>? ReadDecMap(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement el) || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, decimal> result = new(StringComparer.Ordinal);
        foreach (JsonProperty p in el.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDecimal(out decimal val))
            {
                result[p.Name] = val;
            }
        }

        return result;
    }

    private static Dictionary<string, int>? ReadIntMap(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement el) || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, int> result = new(StringComparer.Ordinal);
        foreach (JsonProperty p in el.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int val))
            {
                result[p.Name] = val;
            }
        }

        return result;
    }

    internal static Dictionary<string, string>? ReadStringMap(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement el) || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach (JsonProperty p in el.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString()))
            {
                result[p.Name] = p.Value.GetString()!.Trim();
            }
        }

        return result;
    }

    private static ItemCopy BuildGrantCopy(RuleSet rules, string defaultModule, Definition item, CreationItemGrant grant, string ruleCode, string path, List<ModuleDiagnostic> problems)
    {
        ItemCopy copy = grant.State is null || grant.State.Count == 0
            ? new ItemCopy(item, customUnknownName: grant.UnknownName)
            : ItemStates.Read(
                item,
                grant.State,
                path,
                (errPath, message) => problems.Add(new ModuleDiagnostic(ruleCode, message, item.Module, item.File, errPath)),
                enforceStackBounds: true,
                customUnknownName: grant.UnknownName);

        if (grant.Name is not null)
        {
            copy = copy.WithName(grant.Name);
        }

        if (grant.Cost.HasValue)
        {
            copy = copy.WithCost(grant.Cost.Value);
        }

        if (grant.Weight.HasValue)
        {
            copy = copy.WithWeight(grant.Weight.Value);
        }

        if (grant.Props is not null && grant.Props.Count > 0)
        {
            copy = copy.WithProps(grant.Props);
        }

        if (grant.Spells is not null)
        {
            List<string> resolved = [];
            foreach (string rawSpell in grant.Spells)
            {
                Definition? spell = ResolveByIdOrLocal(rules, DefinitionTypes.Spell, defaultModule, rawSpell);
                if (spell is null)
                {
                    problems.Add(new ModuleDiagnostic(ruleCode, $"Creation hook item grant referenced unknown spell '{rawSpell}'."));
                }
                else
                {
                    resolved.Add(spell.QualifiedId);
                }
            }

            copy = copy.WithSpells(resolved);
        }

        return copy;
    }

    private static List<CreationItemGrant>? ReadItemGrantList(
        JsonElement root,
        string name,
        string ruleCode,
        string hookLabel,
        List<ModuleDiagnostic> problems)
    {
        if (!root.TryGetProperty(name, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<CreationItemGrant> result = [];
        int index = 0;
        foreach (JsonElement item in el.EnumerateArray())
        {
            // Preserve conditional omissions like `[ 'ration', includeTorch ? 'torch' : null ]` or `includeTorch && 'torch'` (R12017-5).
            if (item.ValueKind is JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined)
            {
                index++;
                continue;
            }

            if (item.ValueKind == JsonValueKind.String)
            {
                if (!string.IsNullOrWhiteSpace(item.GetString()))
                {
                    result.Add(new CreationItemGrant(item.GetString()!.Trim()));
                }
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                if (!item.TryGetProperty("item", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idEl.GetString()))
                {
                    problems.Add(new ModuleDiagnostic(ruleCode, $"{hookLabel} '{name}[{index}]' object must include non-empty string 'item'."));
                    index++;
                    continue;
                }

                Dictionary<string, JsonElement>? state = null;
                if (item.TryGetProperty("state", out JsonElement stateEl) && stateEl.ValueKind != JsonValueKind.Null)
                {
                    if (stateEl.ValueKind != JsonValueKind.Object)
                    {
                        problems.Add(new ModuleDiagnostic(ruleCode, $"{hookLabel} '{name}[{index}].state' must be a JSON object."));
                        index++;
                        continue;
                    }

                    state ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (JsonProperty prop in stateEl.EnumerateObject())
                    {
                        state[prop.Name] = prop.Value.Clone();
                    }
                }

                foreach (string shorthand in new[] { ItemStates.Level, ItemStates.Charges, ItemStates.Count, ItemStates.Identified, ItemStates.Cursed })
                {
                    if (item.TryGetProperty(shorthand, out JsonElement shortEl) && shortEl.ValueKind != JsonValueKind.Null)
                    {
                        state ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                        state[shorthand] = shortEl.Clone();
                    }
                }

                string? customName = item.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString()
                    : null;
                string? customUnknownName = item.TryGetProperty("unknown_name", out JsonElement unkEl) && unkEl.ValueKind == JsonValueKind.String
                    ? unkEl.GetString()
                    : null;
                decimal? customCost = null;
                if (item.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind != JsonValueKind.Null)
                {
                    if (costEl.ValueKind != JsonValueKind.Number || !costEl.TryGetDecimal(out decimal parsedCost) || parsedCost < 0m)
                    {
                        problems.Add(new ModuleDiagnostic(ruleCode, $"{hookLabel} '{name}[{index}].cost' must be a nonnegative number."));
                        index++;
                        continue;
                    }

                    customCost = parsedCost;
                }

                decimal? customWeight = null;
                if (item.TryGetProperty("weight", out JsonElement weightEl) && weightEl.ValueKind != JsonValueKind.Null)
                {
                    if (weightEl.ValueKind != JsonValueKind.Number || !weightEl.TryGetDecimal(out decimal parsedWeight) || parsedWeight < 0m)
                    {
                        problems.Add(new ModuleDiagnostic(ruleCode, $"{hookLabel} '{name}[{index}].weight' must be a nonnegative number."));
                        index++;
                        continue;
                    }

                    customWeight = parsedWeight;
                }

                Dictionary<string, Value>? props = null;
                if (item.TryGetProperty("props", out JsonElement propsEl) && propsEl.ValueKind != JsonValueKind.Null)
                {
                    if (propsEl.ValueKind != JsonValueKind.Object)
                    {
                        problems.Add(new ModuleDiagnostic(ruleCode, $"{hookLabel} '{name}[{index}].props' must be a JSON object."));
                        index++;
                        continue;
                    }

                    props = new Dictionary<string, Value>(StringComparer.Ordinal);
                    foreach (JsonProperty prop in propsEl.EnumerateObject())
                    {
                        if (ItemStates.ReadScalar(prop.Value) is Value scalar)
                        {
                            props[prop.Name] = scalar;
                        }
                        else
                        {
                            problems.Add(new ModuleDiagnostic(ruleCode, $"{hookLabel} '{name}[{index}].props.{prop.Name}' must be a number, boolean, or string."));
                        }
                    }
                }

                List<string>? spells = ReadStringList(item, "spells");
                result.Add(new CreationItemGrant(idEl.GetString()!.Trim(), state, customName, customUnknownName, customCost, customWeight, props, spells));
            }
            else
            {
                problems.Add(new ModuleDiagnostic(ruleCode, $"{hookLabel} '{name}[{index}]' must be an item ID string or {{ item, name?, unknown_name?, cost?, weight?, level?, charges?, count?, identified?, cursed?, state?, props?, spells? }} object."));
            }

            index++;
        }

        return result;
    }

    private static JsonArray ItemCopiesToJson(IEnumerable<ItemCopy> copies)
    {
        JsonArray arr = [];
        foreach (ItemCopy copy in copies)
        {
            JsonObject stateObj = [];
            foreach ((string key, Value value) in copy.State.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                stateObj[key] = value.Type switch
                {
                    ExprType.Number => value.Number,
                    ExprType.Boolean => value.Boolean,
                    _ => value.Text,
                };
            }

            JsonObject propsObj = [];
            foreach ((string key, Value value) in copy.Props.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                propsObj[key] = value.Type switch
                {
                    ExprType.Number => value.Number,
                    ExprType.Boolean => value.Boolean,
                    _ => value.Text,
                };
            }

            arr.Add(new JsonObject
            {
                ["item"] = copy.Item.QualifiedId,
                ["name"] = copy.DisplayName,
                ["custom_name"] = copy.CustomName,
                ["unknown_name"] = copy.EffectiveUnknownName,
                ["cost"] = copy.UnitCost,
                ["weight"] = copy.UnitWeight,
                ["level"] = copy.Level,
                ["charges"] = copy.Charges,
                ["count"] = copy.Count,
                ["identified"] = copy.Identified,
                ["cursed"] = copy.Cursed,
                ["state"] = stateObj,
                ["props"] = propsObj,
                ["spells"] = new JsonArray((copy.InscribedSpells ?? []).Select(s => (JsonNode)s).ToArray()),
            });
        }

        return arr;
    }

    private static List<string>? ReadStringList(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string> result = [];
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                result.Add(item.GetString()!.Trim());
            }
        }

        return result;
    }
}
