using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Systemic;

/// <summary>Static entity pattern declared on an <c>interaction</c> rule's <c>subject</c> or <c>target</c>.</summary>
public sealed record EntityPattern(
    string? Id,
    string? Kind,
    IReadOnlySet<string> Tags,
    string? ConditionId,
    string? NotConditionId,
    IReadOnlyDictionary<string, string> State,
    double? Reach = null,
    bool Facing = false,
    bool Los = false);

/// <summary>Normalized interaction rule entry — either an authored <c>interaction</c> definition or a lowered <c>area.objects[].verbs</c> group.</summary>
public sealed record CompiledInteractionRule(
    string Id,
    bool IsLoweredInline,
    Definition Owner,
    IReadOnlyList<string> Verbs,
    IReadOnlyList<string> Aliases,
    EntityPattern? Subject,
    EntityPattern Target,
    bool HasWhen,
    IReadOnlyList<string> Overrides,
    string? Label,
    string? HandlerId,
    bool ConsumeSubject,
    string? Text,
    string? AreaId = null,
    string? ObjectId = null);

/// <summary>Dry-run explanation of one candidate rule evaluated by <see cref="InteractionEngine.Explain"/>.</summary>
public sealed record ExplainCandidate(
    string RuleId,
    bool IsLoweredInline,
    bool Matched,
    string Reason,
    IReadOnlyList<string> Overrides,
    bool OverriddenByWinner);

/// <summary>Full dry-run result returned by <c>tales interact explain</c> (static authoring or live world snapshot; zero state mutation, zero RNG draws).</summary>
public sealed record ExplainResult(
    string Verb,
    string? SubjectSummary,
    string TargetSummary,
    string? WinnerRuleId,
    IReadOnlyList<string> AmbiguousRuleIds,
    IReadOnlyList<ExplainCandidate> Candidates,
    string? SelectedPlace = null,
    string? SelectedArea = null,
    string? TargetKind = null,
    string? ExclusionReason = null,
    string? ExclusionDetail = null,
    double? Distance = null,
    bool? Obstructed = null,
    string? Transmission = null,
    IReadOnlyList<StimulusEngine.ExplainMaterialOutcome>? MaterialOutcomes = null);

/// <summary>One row in the <c>tales interact matrix</c> coverage table (one material or condition across all declared stimuli).</summary>
public sealed record MatrixRow(
    string RowKind,
    string Id,
    string Label,
    string? Slot,
    IReadOnlyDictionary<string, string> Cells);

/// <summary>Complete Stimuli × (Materials + Conditions) matrix with blank cells visible.</summary>
public sealed record InteractionMatrix(
    IReadOnlyList<string> Stimuli,
    IReadOnlyList<MatrixRow> Rows,
    int BlankCells,
    int TotalCells);

/// <summary>
/// Compiles authored <c>interaction</c> definitions + lowered inline <c>area.objects[].verbs</c> groups,
/// validates Catala-style declared <c>overrides</c> &amp; material/condition invariants across the combined
/// loaded module set, executes verb dispatch, and powers <c>tales interact explain</c> and <c>matrix</c>.
/// </summary>
public static class InteractionEngine
{
    /// <summary>The rule set's interaction rules, compiled the first time they are asked for.</summary>
    public static List<CompiledInteractionRule> RulesOf(RuleSet rules) => rules.InteractionRules ??= CompileRules(rules);

    /// <summary>Compiles all authored <c>interaction</c> definitions and lowered inline <c>area.objects[].verbs</c> groups.</summary>
    public static List<CompiledInteractionRule> CompileRules(RuleSet rules)
    {
        List<CompiledInteractionRule> list = [];

        foreach (Definition def in rules.OfType(SystemicDefinitions.Interaction))
        {
            List<string> verbs = SystemicDefinitions.VerbsOf(def);
            List<string> aliases = SystemicDefinitions.AliasesOf(def);
            EntityPattern? subject = def.Json.TryGetProperty("subject", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Object
                ? ParsePattern(rules, def, sEl)
                : null;
            EntityPattern target = def.Json.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Object
                ? ParsePattern(rules, def, tEl)
                : new EntityPattern(null, null, new HashSet<string>(StringComparer.OrdinalIgnoreCase), null, null, new Dictionary<string, string>(StringComparer.Ordinal));
            string? label = def.Json.TryGetProperty("label", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() : null;
            string? handler = def.Json.TryGetProperty("handler", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.String ? hEl.GetString() : null;
            bool consumeSubject = def.Json.TryGetProperty("consume_subject", out JsonElement csEl) && csEl.ValueKind == JsonValueKind.True;
            string? text = def.Json.TryGetProperty("text", out JsonElement txEl) && txEl.ValueKind == JsonValueKind.String ? txEl.GetString() : null;
            list.Add(new CompiledInteractionRule(
                def.QualifiedId,
                IsLoweredInline: false,
                def,
                verbs,
                aliases,
                subject,
                target,
                def.Json.TryGetProperty("when", out _),
                SystemicDefinitions.OverridesOf(def),
                label,
                handler,
                consumeSubject,
                text));
        }

        // Lower inline `area.objects[].verbs` into stable-ID ordered groups (`inline:<area>:<object>:<verb>`).
        foreach (Definition area in rules.OfType(DefinitionTypes.Area))
        {
            if (!area.Json.TryGetProperty("objects", out JsonElement objects) || objects.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement obj in objects.EnumerateArray())
            {
                if (!obj.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.String
                    || !obj.TryGetProperty("verbs", out JsonElement verbsEl) || verbsEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                string objId = idEl.GetString()!;
                HashSet<string> objTags = SystemicDefinitions.ReadTags(obj);
                Dictionary<string, List<string>> aliasesByVerb = new(StringComparer.OrdinalIgnoreCase);
                HashSet<string> verbsWithWhen = new(StringComparer.OrdinalIgnoreCase);
                foreach (JsonElement vEntry in verbsEl.EnumerateArray())
                {
                    if (!vEntry.TryGetProperty("verb", out JsonElement vEl) || vEl.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    string verb = vEl.GetString()!.Trim().ToLowerInvariant();
                    if (vEntry.TryGetProperty("when", out _))
                    {
                        verbsWithWhen.Add(verb);
                    }

                    if (!aliasesByVerb.TryGetValue(verb, out List<string>? alList))
                    {
                        alList = [];
                        aliasesByVerb[verb] = alList;
                    }

                    if (vEntry.TryGetProperty("aliases", out JsonElement alEl) && alEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement a in alEl.EnumerateArray())
                        {
                            if (a.ValueKind == JsonValueKind.String)
                            {
                                string alias = a.GetString()!.Trim().ToLowerInvariant();
                                if (!alList.Contains(alias, StringComparer.OrdinalIgnoreCase))
                                {
                                    alList.Add(alias);
                                }
                            }
                        }
                    }
                }

                foreach ((string verb, List<string> alList) in aliasesByVerb)
                {
                    string stableId = $"inline:{area.QualifiedId}:{objId}:{verb}";
                    EntityPattern target = new(
                        StimulusEngine.ObjectKey(area.QualifiedId, objId),
                        "object",
                        objTags,
                        null,
                        null,
                        new Dictionary<string, string>(StringComparer.Ordinal));
                    list.Add(new CompiledInteractionRule(
                        stableId,
                        IsLoweredInline: true,
                        area,
                        [verb],
                        alList,
                        null,
                        target,
                        HasWhen: verbsWithWhen.Contains(verb),
                        Overrides: [],
                        Label: null,
                        HandlerId: null,
                        ConsumeSubject: false,
                        Text: null,
                        AreaId: area.QualifiedId,
                        ObjectId: objId));
                }
            }
        }

        return list;
    }

    /// <summary>Combined-set validator checking stimulus ownership, condition/material invariants, threshold bands, and Catala-style declared <c>overrides</c>.</summary>
    public static void ValidateSet(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        void Error(Definition def, string code, string path, string message)
        {
            (string module, string file, string jsonPath) = def.DiagnosticLocation(path);
            report(new ModuleDiagnostic(code, message, module, file, jsonPath));
        }

        // 0. Validate `stimulus` module-kind ownership: declared only in `ruleset` or `extension` modules.
        Dictionary<string, ModuleKind> moduleKinds = rules.Modules.ToDictionary(m => m.Manifest.Id, m => m.Manifest.Kind, StringComparer.Ordinal);
        foreach (Definition stim in rules.OfType(SystemicDefinitions.Stimulus))
        {
            if (moduleKinds.TryGetValue(stim.Module, out ModuleKind kind)
                && kind is not (ModuleKind.Ruleset or ModuleKind.Extension))
            {
                Error(stim, "stimulus.module-kind", "$",
                    $"Stimulus '{stim.QualifiedId}' is declared in {kind.ToString().ToLowerInvariant()} module '{stim.Module}'. Declare stimuli only in ruleset or extension modules.");
            }
        }

        // 1. Validate `condition` systemic fields (mutually exclusive intervals, duplicate `ends` thresholds, non-creature modifier roots).
        HashSet<Definition> nonCreatureConditions = [];
        foreach (Definition mat in rules.OfType(SystemicDefinitions.Material))
        {
            foreach (MaterialCatchSpec c in SystemicDefinitions.CatchesOf(mat))
            {
                if (c.BecomesRef is string b && rules.Find(DefinitionTypes.Condition, b, out _, mat.Module) is Definition bc)
                {
                    nonCreatureConditions.Add(bc);
                }

                if (c.AccumulateConditionRef is string a && rules.Find(DefinitionTypes.Condition, a, out _, mat.Module) is Definition ac)
                {
                    nonCreatureConditions.Add(ac);
                }

                if (c.AccumulateBecomesRef is string ab && rules.Find(DefinitionTypes.Condition, ab, out _, mat.Module) is Definition abc)
                {
                    nonCreatureConditions.Add(abc);
                }
            }
        }

        foreach (Definition cond in rules.OfType(DefinitionTypes.Condition))
        {
            int intervalCount = (cond.Json.TryGetProperty("every_ms", out _) ? 1 : 0)
                + (cond.Json.TryGetProperty("every_seconds", out _) ? 1 : 0)
                + (cond.Json.TryGetProperty("every_minutes", out _) ? 1 : 0);
            if (intervalCount > 1)
            {
                Error(cond, "condition.interval", "$", "Specify at most one of every_ms, every_seconds, or every_minutes on a condition.");
            }

            if (SystemicDefinitions.EmitIntervalMsOf(cond) is long iv && iv <= 0)
            {
                Error(cond, "condition.interval", "$", "Periodic emission interval must be greater than 0.");
            }

            // Duplicate at_least in `ends` for the same stimulus is an error.
            HashSet<(string Stim, decimal AtLeast)> seenEnds = [];
            int endIdx = 0;
            foreach (ConditionEndSpec end in SystemicDefinitions.EndsOf(cond))
            {
                if (rules.Find(SystemicDefinitions.Stimulus, end.StimulusRef, out _, cond.Module) is Definition stim)
                {
                    if (!seenEnds.Add((stim.QualifiedId, end.AtLeast)))
                    {
                        Error(cond, "condition.duplicate-threshold", $"$.ends[{endIdx}].at_least",
                            $"Duplicate at_least threshold ({end.AtLeast}) for stimulus '{stim.QualifiedId}' on condition '{cond.QualifiedId}'.");
                    }
                }

                if (end.BecomesRef is string b && rules.Find(DefinitionTypes.Condition, b, out _, cond.Module) is Definition bc)
                {
                    nonCreatureConditions.Add(bc);
                }

                endIdx++;
            }
        }

        // Check non-creature condition modifiers do not reference creature-only `self.<stat>` (only constants, `condition.<v>`, or `self.tag.<t>`).
        foreach (Definition cond in nonCreatureConditions)
        {
            foreach (ExpressionSite site in cond.Expressions)
            {
                if (!site.JsonPath.StartsWith("$.modifiers", StringComparison.Ordinal))
                {
                    continue;
                }

                if (ReferencesCreatureOnlySelf(site.Text))
                {
                    Error(cond, "condition.non-creature-modifier", site.JsonPath,
                        $"Condition '{cond.QualifiedId}' is used by a material or systemic transition (non-creature holders), so its modifier expression '{site.Text}' cannot read creature-only self.<stat>; use constants or condition.<value>.");
                }
            }
        }

        // 2. Validate `material` definitions (duplicate at_least per (bucket, stimulus), overrides targets & cycles, co-occurring material conflicts).
        List<Definition> materials = rules.OfType(SystemicDefinitions.Material).ToList();
        Dictionary<string, HashSet<string>> materialOverrides = new(StringComparer.Ordinal);
        foreach (Definition mat in materials)
        {
            HashSet<(string Bucket, string Stim, decimal AtLeast)> seenCatches = [];
            int cIdx = 0;
            foreach (MaterialCatchSpec caught in SystemicDefinitions.CatchesOf(mat))
            {
                if (caught.AtLeast <= 0m)
                {
                    Error(mat, "material.threshold", $"$.catches[{cIdx}].at_least", "at_least must be greater than 0.");
                }

                if (caught.AccumulateConditionRef is not null && (caught.AccumulateAt is null || caught.AccumulateAt <= 0m))
                {
                    Error(mat, "material.accumulate", $"$.catches[{cIdx}].at", "accumulate catches require a positive \"at\" threshold.");
                }

                if (rules.Find(SystemicDefinitions.Stimulus, caught.StimulusRef, out _, mat.Module) is Definition stim)
                {
                    string bucket = StimulusEngine.CatchBucketKey(rules, mat, caught);
                    if (!seenCatches.Add((bucket, stim.QualifiedId, caught.AtLeast)))
                    {
                        Error(mat, "material.duplicate-threshold", $"$.catches[{cIdx}].at_least",
                            $"Duplicate at_least threshold ({caught.AtLeast}) for stimulus '{stim.QualifiedId}' in bucket '{bucket}' on material '{mat.QualifiedId}'.");
                    }
                }

                cIdx++;
            }

            HashSet<string> ovs = new(StringComparer.Ordinal);
            foreach (string ovRef in SystemicDefinitions.OverridesOf(mat))
            {
                if (rules.Find(SystemicDefinitions.Material, ovRef, out _, mat.Module) is Definition target)
                {
                    ovs.Add(target.QualifiedId);
                }
            }

            materialOverrides[mat.QualifiedId] = ovs;
        }

        CheckOverrideCycles(materials.ToDictionary(m => m.QualifiedId, m => m, StringComparer.Ordinal), materialOverrides, "material.override-cycle", Error);

        // Co-occurring material tag check across all loaded definitions (items, area objects, interactables, tileset tiles, characters).
        CheckCoOccurringMaterials(rules, materials, materialOverrides, Error);

        // 3. Validate `interaction` definitions (verbs present, overrides targets exist & acyclic, Catala-style overlap check).
        List<CompiledInteractionRule> allCompiled = CompileRules(rules);
        Dictionary<string, CompiledInteractionRule> byId = allCompiled.ToDictionary(r => r.Id, r => r, StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> ruleOverrides = new(StringComparer.Ordinal);

        foreach (CompiledInteractionRule rule in allCompiled.Where(r => !r.IsLoweredInline))
        {
            if (rule.Verbs.Count == 0)
            {
                Error(rule.Owner, "interaction.verb-required", "$", $"Interaction '{rule.Id}' must declare \"verb\" or non-empty \"verbs\".");
            }

            if (rule.Owner.Json.TryGetProperty("operations", out JsonElement opsEl) && opsEl.ValueKind == JsonValueKind.Array)
            {
                int opIdx = 0;
                foreach (JsonElement opEl in opsEl.EnumerateArray())
                {
                    if (opEl.ValueKind == JsonValueKind.Object
                        && opEl.TryGetProperty("op", out JsonElement opNameEl)
                        && opNameEl.ValueKind == JsonValueKind.String)
                    {
                        string opName = opNameEl.GetString()!;
                        if (opName == "set_var")
                        {
                            if (!opEl.TryGetProperty("key", out JsonElement kEl) || kEl.ValueKind != JsonValueKind.String)
                            {
                                Error(rule.Owner, "interaction.set-var-key", $"$.operations[{opIdx}]", "set_var requires a \"key\" naming a declared variable.");
                            }
                            else if (rules.Find(DefinitionTypes.Variable, kEl.GetString()!, out _, rule.Owner.Module) is null)
                            {
                                Error(rule.Owner, "interaction.set-var-unknown", $"$.operations[{opIdx}].key",
                                    $"set_var references unknown variable '{kEl.GetString()}'.");
                            }
                        }
                        else if (opName == "event"
                            && (!opEl.TryGetProperty("event", out JsonElement eEl) || eEl.ValueKind != JsonValueKind.String))
                        {
                            Error(rule.Owner, "interaction.event-required", $"$.operations[{opIdx}]", "event op requires an \"event\" reference.");
                        }
                    }

                    opIdx++;
                }
            }

            HashSet<string> ovs = new(StringComparer.Ordinal);
            int idx = 0;
            foreach (string ovRef in rule.Overrides)
            {
                string? resolvedId = ResolveOverrideId(rules, rule.Owner, ovRef, byId);
                if (resolvedId is null)
                {
                    Error(rule.Owner, "interaction.override-missing", $"$.overrides[{idx}]",
                        $"Override target '{ovRef}' on interaction '{rule.Id}' does not match any interaction rule or lowered inline group.");
                }
                else if (resolvedId == rule.Id)
                {
                    Error(rule.Owner, "interaction.override-self", $"$.overrides[{idx}]",
                        $"Interaction '{rule.Id}' cannot override itself.");
                }
                else
                {
                    ovs.Add(resolvedId);
                }

                idx++;
            }

            ruleOverrides[rule.Id] = ovs;
        }

        foreach (CompiledInteractionRule rule in allCompiled.Where(r => r.IsLoweredInline))
        {
            ruleOverrides[rule.Id] = [];
        }

        // Cycle check on interaction overrides.
        Dictionary<string, Definition> ruleOwners = allCompiled.Where(r => !r.IsLoweredInline).ToDictionary(r => r.Id, r => r.Owner, StringComparer.Ordinal);
        CheckOverrideCycles(ruleOwners, ruleOverrides, "interaction.override-cycle", Error);

        // Collect loaded entities (kind, id, tags) so incomparable tag sets (e.g. `igniter` vs `water_source`)
        // only count as overlapping when a loaded entity actually carries both tag sets.
        List<(string Kind, string Id, string QualifiedId, HashSet<string> Tags)> loadedEntities = CollectLoadedEntities(rules);

        // Overlap check between every pair of authored `interaction` rules.
        List<CompiledInteractionRule> authored = allCompiled.Where(r => !r.IsLoweredInline).ToList();
        for (int i = 0; i < authored.Count; i++)
        {
            for (int j = i + 1; j < authored.Count; j++)
            {
                CompiledInteractionRule a = authored[i];
                CompiledInteractionRule b = authored[j];
                if (!RulesCanOverlap(a, b, loadedEntities))
                {
                    continue;
                }

                if (OverridesTransitively(ruleOverrides, a.Id, b.Id) || OverridesTransitively(ruleOverrides, b.Id, a.Id))
                {
                    continue;
                }

                string hint = SpecificityHint(a, b);
                Error(b.Owner, "interaction.overlap", "$",
                    $"Interaction '{b.Id}' overlaps with '{a.Id}' without a declared \"overrides\" edge. {hint}");
            }
        }
    }

    /// <summary>Executes an authored verb interaction (or returns null if no authored rule matches, allowing fallback to built-in handlers).</summary>
    public static List<PlayFact>? TryExecuteVerb(
        CampaignRunner runner,
        string verb,
        string? subjectToken,
        string targetToken,
        DiceRoller dice,
        ConditionClockIndex index,
        IReadOnlyDictionary<string, Func<InteractionHandlerContext, string?>>? tsHandlers = null)
    {
        string normVerb = verb.Trim().ToLowerInvariant();
        ResolvedEntity? target = ResolveEntityToken(runner, targetToken, preferInventory: false);
        if (target is null)
        {
            return null;
        }

        ResolvedEntity? subject = string.IsNullOrWhiteSpace(subjectToken)
            ? null
            : ResolveEntityToken(runner, subjectToken, preferInventory: true);
        if (!string.IsNullOrWhiteSpace(subjectToken) && subject is null)
        {
            return null;
        }

        List<CompiledInteractionRule> rules = RulesOf(runner.Rules);
        Dictionary<string, CompiledInteractionRule> byId = rules.ToDictionary(r => r.Id, r => r, StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> overrides = BuildOverrideGraph(runner.Rules, rules, byId);

        List<CompiledInteractionRule> matching = [];
        List<(CompiledInteractionRule Rule, string Reason)> spatiallyBlocked = [];
        foreach (CompiledInteractionRule rule in rules.Where(r => !r.IsLoweredInline))
        {
            if (!MatchesVerb(rule, normVerb))
            {
                continue;
            }

            if ((rule.Subject is null) != (subject is null))
            {
                continue;
            }

            if (rule.Subject is not null && !MatchesPattern(runner.Rules, rule.Subject, subject!))
            {
                continue;
            }

            if (!MatchesPattern(runner.Rules, rule.Target, target))
            {
                continue;
            }

            if (rule.HasWhen && !EvaluateWhen(runner, rule.Owner, dice, StimulusEngine.ResolveScopeArea(runner, target)))
            {
                continue;
            }

            if (!CheckSpatialConstraints(runner, rule.Target, target, out string spatialReason))
            {
                spatiallyBlocked.Add((rule, spatialReason));
                continue;
            }

            matching.Add(rule);
        }

        // Behaviors attached to a board object target answer first, as for the object verbs, before the
        // winning rule (and its module-wide interaction.handle hook) commits. When every rule is spatially
        // blocked, they still answer if the board verb parser can reach the object; if all pass, the rule's
        // refusal stands.
        if ((matching.Count > 0 || spatiallyBlocked.Count > 0)
            && target.Place.Kind == EntityPlaceKind.AreaObject
            && target.Place.AreaId is string objectArea
            && target.Place.TargetId is string objectId
            && runner.Rules.Find(DefinitionTypes.Area, objectArea, out _) is Definition area
            && (matching.Count > 0 || runner.AreaObjects.IsInReach(area, objectId)))
        {
            List<PlayFact> attachedFacts = [];
            if (runner.Board.DispatchAttachedVerb(area, objectId, normVerb, string.IsNullOrWhiteSpace(subjectToken) ? null : subjectToken.Trim(), dice, attachedFacts))
            {
                return attachedFacts;
            }
        }

        if (matching.Count == 0)
        {
            if (spatiallyBlocked.Count > 0)
            {
                List<(CompiledInteractionRule Rule, string Reason)> blockedWinners = spatiallyBlocked
                    .Where(c => !spatiallyBlocked.Any(o => o.Rule.Id != c.Rule.Id && OverridesTransitively(overrides, o.Rule.Id, c.Rule.Id)))
                    .ToList();
                return [new RefusedFact(blockedWinners[0].Reason)];
            }

            return null;
        }

        // Remove any matching rule overridden by another matching rule.
        List<CompiledInteractionRule> winners = matching
            .Where(candidate => !matching.Any(other => other.Id != candidate.Id && OverridesTransitively(overrides, other.Id, candidate.Id)))
            .ToList();

        CompiledInteractionRule winner = winners[0];
        List<PlayFact> facts = [];
        ExecuteRule(runner, winner, normVerb, subject, target, dice, index, facts, tsHandlers);
        return facts;
    }

    /// <summary>Queries all authored rules currently applicable to <paramref name="targetToken"/> (and optional <paramref name="subjectToken"/>).</summary>
    public static List<(string RuleId, string Verb, string Label)> QueryVerbs(CampaignRunner runner, string targetToken, string? subjectToken = null)
    {
        ResolvedEntity? target = ResolveEntityToken(runner, targetToken, preferInventory: false, allowDice: false);
        if (target is null)
        {
            return [];
        }

        ResolvedEntity? subject = string.IsNullOrWhiteSpace(subjectToken)
            ? null
            : ResolveEntityToken(runner, subjectToken, preferInventory: true, allowDice: false);

        List<CompiledInteractionRule> rules = RulesOf(runner.Rules);
        List<(string RuleId, string Verb, string Label)> results = [];
        foreach (CompiledInteractionRule rule in rules)
        {
            if ((rule.Subject is null) != (subject is null))
            {
                continue;
            }

            if (rule.Subject is not null && !MatchesPattern(runner.Rules, rule.Subject, subject!))
            {
                continue;
            }

            if (!MatchesPattern(runner.Rules, rule.Target, target))
            {
                continue;
            }

            string verb = rule.Verbs.FirstOrDefault() ?? "use";
            string label = rule.Label ?? (subject is null ? $"{verb} {target.Name}" : $"{verb} {subject.Name} on {target.Name}");
            results.Add((rule.Id, verb, label));
        }

        return results;
    }

    /// <summary>
    /// Lists authored systemic interaction verbs applicable to an area object (for <c>observe.objects[].verbs</c>
    /// and <c>look</c>), covering both unary rules (<c>vent window_north</c>) and binary rules
    /// (<c>use water_flask on curtain</c> when a matching item is carried, or a requirement hint when not yet carried).
    /// </summary>
    public static List<ActiveObjectVerb> VisibleVerbsForObject(CampaignRunner runner, string objectId, IReadOnlySet<string>? existingVerbs = null)
    {
        ResolvedEntity? target = StimulusEngine.Resolve(runner, EntityPlace.AreaObject(runner.State.Area.QualifiedId, objectId));
        if (target is null)
        {
            return [];
        }

        List<CompiledInteractionRule> rules = RulesOf(runner.Rules);
        List<ResolvedEntity>? carriedItems = null;
        List<ActiveObjectVerb> result = [];
        HashSet<string> seenCommands = new(StringComparer.OrdinalIgnoreCase);

        foreach (CompiledInteractionRule rule in rules)
        {
            if (rule.IsLoweredInline || !MatchesPattern(runner.Rules, rule.Target, target))
            {
                continue;
            }

            if (rule.HasWhen && !runner.IsTrue(rule.Owner, "$.when", StimulusEngine.ResolveScopeArea(runner, target)))
            {
                continue;
            }

            string verb = rule.Verbs.FirstOrDefault() ?? "use";
            bool spatialOk = CheckSpatialConstraints(runner, rule.Target, target, out string spatialReason);

            if (rule.Subject is null)
            {
                if (existingVerbs is not null && existingVerbs.Contains(verb))
                {
                    continue;
                }

                string command = $"{verb} {objectId}";
                if (!seenCommands.Add(command))
                {
                    continue;
                }

                string label = rule.Label ?? $"{verb} {target.Name}";
                result.Add(new ActiveObjectVerb(verb, label, command, Available: spatialOk, Hint: spatialOk ? null : spatialReason));
            }
            else
            {
                carriedItems ??= EnumerateCarriedItems(runner);
                List<ResolvedEntity> matchingSubjects = [];
                HashSet<string> seenItemIds = new(StringComparer.OrdinalIgnoreCase);
                foreach (ResolvedEntity item in carriedItems)
                {
                    string itemId = item.ItemCopy?.Item.Id ?? item.LocalId ?? item.Name;
                    if (seenItemIds.Contains(itemId))
                    {
                        continue;
                    }

                    if (MatchesPattern(runner.Rules, rule.Subject, item))
                    {
                        seenItemIds.Add(itemId);
                        matchingSubjects.Add(item);
                    }
                }

                if (matchingSubjects.Count > 0)
                {
                    foreach (ResolvedEntity subject in matchingSubjects)
                    {
                        string subjectId = subject.ItemCopy?.Item.Id ?? subject.LocalId ?? subject.Name;
                        string command = $"{verb} {subjectId} on {objectId}";
                        if (!seenCommands.Add(command))
                        {
                            continue;
                        }

                        string label = rule.Label ?? $"{verb} {subject.Name} on {target.Name}";
                        result.Add(new ActiveObjectVerb(verb, label, command, Available: spatialOk, Hint: spatialOk ? null : spatialReason));
                    }
                }
                else
                {
                    string req = DescribeSubjectRequirement(runner.Rules, rule.Subject);
                    string command = $"{verb} <item> on {objectId}";
                    if (!seenCommands.Add(command))
                    {
                        continue;
                    }

                    string label = rule.Label ?? $"{verb} <item> on {target.Name}";
                    result.Add(new ActiveObjectVerb(verb, label, command, Available: false, Hint: req));
                }
            }
        }

        result.Sort((a, b) => b.Available.CompareTo(a.Available));
        return result;
    }

    /// <summary>Returns <see langword="true"/> when any authored systemic interaction rule supports <paramref name="verb"/> on <paramref name="objectId"/> (ignoring spatial reach).</summary>
    public static bool ObjectSupportsVerb(CampaignRunner runner, string objectId, string verb)
    {
        ResolvedEntity? target = StimulusEngine.Resolve(runner, EntityPlace.AreaObject(runner.State.Area.QualifiedId, objectId));
        if (target is null)
        {
            return false;
        }

        string normVerb = verb.Trim().ToLowerInvariant();
        foreach (CompiledInteractionRule rule in RulesOf(runner.Rules))
        {
            if (rule.IsLoweredInline)
            {
                continue;
            }

            if (MatchesVerb(rule, normVerb) && MatchesPattern(runner.Rules, rule.Target, target))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Produces a helpful refusal hint when a player types a bare two-word item verb (such as <c>use water_flask</c>
    /// or <c>pour water_bucket</c>) without specifying a target or party member.
    /// </summary>
    public static string? HintForBareItemCommand(CampaignRunner runner, string verb, string itemToken)
    {
        if (runner.State.Party.Count == 0 || string.IsNullOrWhiteSpace(itemToken))
        {
            return null;
        }

        ResolvedEntity? item = FindCarriedItem(runner, itemToken.Trim());
        if (item is null)
        {
            return null;
        }

        string normVerb = verb.Trim().ToLowerInvariant();
        string itemId = item.ItemCopy?.Item.Id ?? item.LocalId ?? item.Name;
        List<CompiledInteractionRule> matchingRules = [];
        foreach (CompiledInteractionRule rule in RulesOf(runner.Rules))
        {
            if (rule.IsLoweredInline || rule.Subject is null)
            {
                continue;
            }

            if (MatchesVerb(rule, normVerb) && MatchesPattern(runner.Rules, rule.Subject, item))
            {
                matchingRules.Add(rule);
            }
        }

        bool selfUsable = normVerb == "use" && item.ItemCopy?.Item.Json.TryGetProperty("use", out _) == true;
        if (matchingRules.Count > 0)
        {
            // Discover all currently reachable spatial targets across every registered IWorldTargetProvider
            // (area objects, actors, tactical bodies, and SDK targets such as Beacons), honoring concealment and reach.
            List<string> reachableTargets = [];
            CampaignContext hintCtx = new(runner, null, []);
            foreach (WorldTarget wt in runner.Rules.Domains.EnumerateSpatialTargets(hintCtx, runner.State.Area.QualifiedId))
            {
                if (wt.Concealed || string.Equals(wt.Kind, "item", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                ResolvedEntity target = StimulusEngine.FromWorldTarget(runner, wt);
                if (matchingRules.Any(r => MatchesPattern(runner.Rules, r.Target, target) && CheckSpatialConstraints(runner, r.Target, target, out _)))
                {
                    reachableTargets.Add(wt.LocalId ?? wt.Name);
                }
            }

            if (matchingRules.Any(r => string.Equals(r.Target.Kind, CharacterTargetProvider.Kind, StringComparison.OrdinalIgnoreCase)))
            {
                reachableTargets.Add("self");
            }

            string targetList = reachableTargets.Count > 0
                ? $" (in reach: {string.Join(", ", reachableTargets.Distinct(StringComparer.OrdinalIgnoreCase).Take(6))})"
                : "";
            string selfHint = selfUsable ? $" Or: use 1 {itemId}." : "";
            return $"Specify a target: {normVerb} {itemId} on <target>{targetList}.{selfHint}";
        }

        if (selfUsable)
        {
            return $"Specify a member: use 1 {itemId} (syntax: use <member> <item>).";
        }

        if (normVerb == "use")
        {
            return $"Usage: use <member> {itemId} or use {itemId} on <target>.";
        }

        return null;
    }

    /// <summary>
    /// Explains why an authored systemic interaction command failed to match any rule
    /// (for example <c>fill water_flask on sink</c> when <c>fill</c> on <c>sink</c> requires
    /// <c>water_bucket_empty</c>, or a missing carried item, or an unmet target condition)
    /// so the runner emits an actionable interaction refusal instead of <c>"not a command"</c>.
    /// </summary>
    public static string? ExplainRefusal(CampaignRunner runner, string verb, string? subjectToken, string targetToken)
    {
        string normVerb = verb.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normVerb))
        {
            return null;
        }

        List<CompiledInteractionRule> verbRules = RulesOf(runner.Rules)
            .Where(r => !r.IsLoweredInline && MatchesVerb(r, normVerb))
            .ToList();
        if (verbRules.Count == 0)
        {
            return string.IsNullOrWhiteSpace(subjectToken)
                ? HintForBareItemCommand(runner, normVerb, targetToken)
                : null;
        }

        ResolvedEntity? target = ResolveEntityToken(runner, targetToken, preferInventory: false);
        ResolvedEntity? subject = string.IsNullOrWhiteSpace(subjectToken)
            ? null
            : ResolveEntityToken(runner, subjectToken, preferInventory: true);

        if (!string.IsNullOrWhiteSpace(subjectToken))
        {
            if (target is null)
            {
                return $"Could not find '{targetToken}' to {normVerb} on.";
            }

            List<CompiledInteractionRule> targetBinaryRules = verbRules
                .Where(r => r.Subject is not null && MatchesPattern(runner.Rules, r.Target, target))
                .ToList();
            if (targetBinaryRules.Count > 0)
            {
                string reqs = string.Join(" or ", targetBinaryRules
                    .Select(r => DescribeSubjectRequirement(runner.Rules, r.Subject!))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
                return subject is null
                    ? $"You aren't carrying '{subjectToken}' to {normVerb} on {target.Name} ({reqs})."
                    : $"{subject.Name} can't be used to {normVerb} {target.Name} ({reqs}).";
            }

            if (subject is not null)
            {
                List<CompiledInteractionRule> subjectMatchedRules = verbRules
                    .Where(r => r.Subject is not null && MatchesPattern(runner.Rules, r.Subject, subject))
                    .ToList();
                string? condReason = DescribeTargetConditionMismatch(runner.Rules, subjectMatchedRules, target);
                if (condReason is not null)
                {
                    return $"{subject.Name} can't {normVerb} {target.Name}: {condReason}.";
                }

                return $"You can't {normVerb} {subject.Name} on {target.Name}.";
            }

            return $"You aren't carrying '{subjectToken}' to {normVerb} on {target.Name}.";
        }

        // Unary `<verb> <token>`: check bare item hint first if token is a carried item used as a subject.
        if (HintForBareItemCommand(runner, normVerb, targetToken) is string bareItemHint)
        {
            return bareItemHint;
        }

        if (target is not null)
        {
            List<CompiledInteractionRule> targetBinaryRules = verbRules
                .Where(r => r.Subject is not null && MatchesPattern(runner.Rules, r.Target, target))
                .ToList();
            if (targetBinaryRules.Count > 0)
            {
                string reqs = string.Join(" or ", targetBinaryRules
                    .Select(r => DescribeSubjectRequirement(runner.Rules, r.Subject!))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
                string targetId = target.LocalId ?? targetToken;
                return $"You need an item to {normVerb} {target.Name} ({reqs}). Try: {normVerb} <item> on {targetId}.";
            }

            List<CompiledInteractionRule> unaryRules = verbRules.Where(r => r.Subject is null).ToList();
            string? condReason = DescribeTargetConditionMismatch(runner.Rules, unaryRules, target);
            if (condReason is not null)
            {
                return $"You can't {normVerb} {target.Name}: {condReason}.";
            }

            return $"You can't {normVerb} {target.Name}.";
        }

        return null;
    }

    private static string? DescribeTargetConditionMismatch(RuleSet rules, IReadOnlyList<CompiledInteractionRule> candidates, ResolvedEntity target)
    {
        foreach (CompiledInteractionRule rule in candidates)
        {
            if (rule.Target.ConditionId is string reqCond)
            {
                Definition? cond = rules.Find(DefinitionTypes.Condition, reqCond, out _);
                if (cond is not null && !target.Conditions.Contains(cond))
                {
                    return $"{target.Name} is not {cond.Name}";
                }
            }

            if (rule.Target.NotConditionId is string forbidCond)
            {
                Definition? cond = rules.Find(DefinitionTypes.Condition, forbidCond, out _);
                if (cond is not null && target.Conditions.Contains(cond))
                {
                    return $"{target.Name} is already {cond.Name}";
                }
            }
        }

        return null;
    }

    private static string DescribeSubjectRequirement(RuleSet rules, EntityPattern subject)
    {
        if (!string.IsNullOrWhiteSpace(subject.Id))
        {
            Definition? item = rules.Find(DefinitionTypes.Item, subject.Id, out _)
                ?? rules.OfType(DefinitionTypes.Item).FirstOrDefault(d => string.Equals(d.Id, subject.Id, StringComparison.OrdinalIgnoreCase));
            return item is not null
                ? $"Requires {item.Name} ({item.Id})"
                : $"Requires {subject.Id}";
        }

        if (subject.Tags.Count > 0)
        {
            string kind = string.IsNullOrWhiteSpace(subject.Kind) ? "item" : subject.Kind;
            return $"Requires {kind} ({string.Join(", ", subject.Tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))})";
        }

        return $"Requires {subject.Kind ?? "item"}";
    }

    private static List<ResolvedEntity> EnumerateCarriedItems(CampaignRunner runner)
    {
        List<ResolvedEntity> list = [];
        IReadOnlyList<ItemCopy?> shared = runner.State.Inventory.CopyCells;
        for (int c = 0; c < shared.Count; c++)
        {
            if (shared[c] is not null && StimulusEngine.Resolve(runner, EntityPlace.StashItem(runner.State.Characters.Id, c)) is ResolvedEntity e)
            {
                list.Add(e);
            }
        }

        for (int m = 0; m < runner.State.Party.Count; m++)
        {
            Character member = runner.State.Party[m];
            IReadOnlyList<ItemCopy?> pack = member.Pack.CopyCells;
            for (int c = 0; c < pack.Count; c++)
            {
                if (pack[c] is not null && StimulusEngine.Resolve(runner, EntityPlace.PackItem(member.Id, c)) is ResolvedEntity e)
                {
                    list.Add(e);
                }
            }

            Dictionary<string, int> slotPos = new(StringComparer.Ordinal);
            for (int e = 0; e < member.Equipment.Count; e++)
            {
                ItemCopy copy = member.Equipment.CopyAt(e);
                string slot = StimulusEngine.SlotOfItem(runner.Rules, copy.Item);
                int pos = slotPos.GetValueOrDefault(slot);
                slotPos[slot] = pos + 1;
                if (StimulusEngine.Resolve(runner, EntityPlace.WornItem(member.Id, slot, pos)) is ResolvedEntity worn)
                {
                    list.Add(worn);
                }
            }
        }

        return list;
    }

    /// <summary>Static dry-run explanation of why rules match, fail, or override each other for <c>tales interact explain</c>.</summary>
    public static ExplainResult Explain(
        RuleSet rules,
        string verb,
        string? subjectIdOrKind,
        IReadOnlySet<string>? subjectTags,
        string targetIdOrKind,
        IReadOnlySet<string>? targetTags,
        IReadOnlySet<string>? targetConditions = null,
        string? stimulusOverride = null,
        decimal? amountOverride = null)
    {
        string normVerb = verb.Trim().ToLowerInvariant();
        HashSet<string> sTags = new(subjectTags ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        HashSet<string> tTags = new(targetTags ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        string? sKind = null;
        string? tKind = null;
        string? sResolvedId = null;
        string? tResolvedId = null;
        string? tSelectedPlace = null;
        string? tSelectedArea = null;

        // Enrich tags/kind automatically if the caller passed a known definition ID or display name (item, area object, or SDK definition).
        if (!string.IsNullOrWhiteSpace(subjectIdOrKind))
        {
            Definition? sItem = rules.Find(DefinitionTypes.Item, subjectIdOrKind, out _)
                ?? rules.OfType(DefinitionTypes.Item).FirstOrDefault(i => string.Equals(i.Name, subjectIdOrKind, StringComparison.OrdinalIgnoreCase));
            if (sItem is not null)
            {
                sKind = "item";
                sResolvedId = sItem.QualifiedId;
                foreach (string t in SystemicDefinitions.ReadTags(sItem.Json))
                {
                    sTags.Add(t);
                }
            }
        }

        Definition? tItem = rules.Find(DefinitionTypes.Item, targetIdOrKind, out _)
            ?? rules.OfType(DefinitionTypes.Item).FirstOrDefault(i => string.Equals(i.Name, targetIdOrKind, StringComparison.OrdinalIgnoreCase));
        if (tItem is not null)
        {
            tKind = "item";
            tResolvedId = tItem.QualifiedId;
            foreach (string t in SystemicDefinitions.ReadTags(tItem.Json))
            {
                tTags.Add(t);
            }
        }
        else
        {
            foreach (Definition area in rules.OfType(DefinitionTypes.Area))
            {
                if (area.Json.TryGetProperty("objects", out JsonElement objs) && objs.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement obj in objs.EnumerateArray())
                    {
                        string oid = obj.GetProperty("id").GetString()!;
                        string oName = obj.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString()! : oid;
                        bool aliasMatch = obj.TryGetProperty("aliases", out JsonElement alEl) && alEl.ValueKind == JsonValueKind.Array
                            && alEl.EnumerateArray().Any(a => a.ValueKind == JsonValueKind.String && string.Equals(a.GetString(), targetIdOrKind, StringComparison.OrdinalIgnoreCase));
                        string qualifiedObjKey = StimulusEngine.ObjectKey(area.QualifiedId, oid);
                        if (string.Equals(oid, targetIdOrKind, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(qualifiedObjKey, targetIdOrKind, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(oName, targetIdOrKind, StringComparison.OrdinalIgnoreCase)
                            || aliasMatch)
                        {
                            tKind = "object";
                            tResolvedId = qualifiedObjKey;
                            tSelectedPlace = EntityPlace.AreaObject(area.QualifiedId, oid).Key;
                            tSelectedArea = area.QualifiedId;
                            foreach (string t in SystemicDefinitions.ReadTags(obj))
                            {
                                tTags.Add(t);
                            }

                            break;
                        }
                    }

                    if (tResolvedId is not null)
                    {
                        break;
                    }
                }
            }

            // Fall back to any registered SDK/domain definition type (for example SDK-only Beacons).
            if (tResolvedId is null)
            {
                string lookupToken = targetIdOrKind;
                string? explicitPrefix = null;
                if (rules.Domains.HasTargetPrefix(targetIdOrKind))
                {
                    int colon = targetIdOrKind.IndexOf(':');
                    if (colon > 0 && colon < targetIdOrKind.Length - 1)
                    {
                        explicitPrefix = targetIdOrKind[..colon];
                        lookupToken = targetIdOrKind[(colon + 1)..];
                    }
                }

                foreach (Definition def in rules.Definitions)
                {
                    if (explicitPrefix is not null && !string.Equals(def.Type.Name, explicitPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.Equals(def.Id, lookupToken, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(def.QualifiedId, lookupToken, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(def.Name, lookupToken, StringComparison.OrdinalIgnoreCase))
                    {
                        tKind = def.Type.Name;
                        tResolvedId = def.QualifiedId;
                        tSelectedPlace = $"{def.Type.Name}:{def.QualifiedId}";
                        if (def.Json.TryGetProperty("area", out _) && rules.TryReference(def, "$.area") is Definition defArea)
                        {
                            tSelectedArea = defArea.QualifiedId;
                        }

                        tTags.Add(def.Type.Name);
                        foreach (string t in SystemicDefinitions.ReadTags(def.Json))
                        {
                            tTags.Add(t);
                        }

                        break;
                    }
                }
            }
        }

        List<CompiledInteractionRule> all = RulesOf(rules);
        Dictionary<string, CompiledInteractionRule> byId = all.ToDictionary(r => r.Id, r => r, StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> overrides = BuildOverrideGraph(rules, all, byId);

        List<CompiledInteractionRule> matchedRules = [];
        List<(CompiledInteractionRule Rule, bool Matched, string Reason)> rawEval = [];

        foreach (CompiledInteractionRule rule in all)
        {
            if (!MatchesVerb(rule, normVerb))
            {
                continue;
            }

            if ((rule.Subject is null) != string.IsNullOrWhiteSpace(subjectIdOrKind))
            {
                rawEval.Add((rule, false, rule.Subject is null ? "rule takes no subject" : "rule requires a subject"));
                continue;
            }

            if (rule.Subject is not null && !MatchesStaticSummary(rule.Subject, subjectIdOrKind!, sResolvedId, sKind, sTags, null, out string sReason))
            {
                rawEval.Add((rule, false, $"subject: {sReason}"));
                continue;
            }

            if (!MatchesStaticSummary(rule.Target, targetIdOrKind, tResolvedId, tKind, tTags, targetConditions, out string tReason))
            {
                rawEval.Add((rule, false, $"target: {tReason}"));
                continue;
            }

            List<string> notes = [];
            if (rule.HasWhen)
            {
                string? whenExpr = !rule.IsLoweredInline && rule.Owner.Json.TryGetProperty("when", out JsonElement wEl) && wEl.ValueKind == JsonValueKind.String
                    ? wEl.GetString()
                    : null;
                notes.Add(whenExpr is not null ? $"when: {whenExpr}" : "runtime when guard present");
            }

            if (rule.Target.Reach is double r)
            {
                notes.Add($"reach<={r}");
            }

            if (rule.Target.Facing)
            {
                notes.Add("facing");
            }

            if (rule.Target.Los)
            {
                notes.Add("los");
            }

            matchedRules.Add(rule);
            rawEval.Add((rule, true, notes.Count > 0 ? $"matched ({string.Join(", ", notes)})" : "matched"));
        }

        List<CompiledInteractionRule> winners = matchedRules
            .Where(c => !matchedRules.Any(o => o.Id != c.Id && OverridesTransitively(overrides, o.Id, c.Id)))
            .ToList();

        string? winnerId = winners.Count == 1 ? winners[0].Id : null;
        List<string> ambiguous = winners.Count > 1 ? winners.Select(w => w.Id).ToList() : [];

        List<ExplainCandidate> candidates = rawEval.Select(item =>
        {
            bool overriddenByWinner = item.Matched && winners.Any(w => w.Id != item.Rule.Id && OverridesTransitively(overrides, w.Id, item.Rule.Id));
            return new ExplainCandidate(
                item.Rule.Id,
                item.Rule.IsLoweredInline,
                item.Matched,
                overriddenByWinner ? $"overridden by {winnerId ?? string.Join(", ", ambiguous)}" : item.Reason,
                item.Rule.Overrides,
                overriddenByWinner);
        }).ToList();

        List<StimulusEngine.ExplainMaterialOutcome> materialOutcomes = [];
        if (winners.Count == 1)
        {
            foreach ((Definition stim, decimal amount, _) in CollectRuleStimuli(rules, winners[0]))
            {
                materialOutcomes.Add(StimulusEngine.PreviewStatic(rules, stim, amount, tTags, targetConditions));
            }
        }

        if (!string.IsNullOrWhiteSpace(stimulusOverride)
            && rules.Find(SystemicDefinitions.Stimulus, stimulusOverride, out _) is Definition explicitStim)
        {
            materialOutcomes.Add(StimulusEngine.PreviewStatic(rules, explicitStim, amountOverride ?? 1m, tTags, targetConditions));
        }

        return new ExplainResult(
            normVerb,
            subjectIdOrKind,
            targetIdOrKind,
            winnerId,
            ambiguous,
            candidates,
            SelectedPlace: tSelectedPlace,
            SelectedArea: tSelectedArea,
            TargetKind: tKind,
            ExclusionReason: winnerId is null && ambiguous.Count == 0 && materialOutcomes.Count == 0 ? "no_matching_rule" : null,
            MaterialOutcomes: materialOutcomes);
    }

    /// <summary>
    /// Live dry-run explanation against a running or loaded <see cref="CampaignRunner"/> with ZERO
    /// state mutation and ZERO random draws. Reports the selected canonical place &amp; area, matched/overridden
    /// rules, reach/obstruction/facing/guard/transmission exclusions, and material reaction outcomes.
    /// </summary>
    public static ExplainResult ExplainLive(
        CampaignRunner runner,
        string verb,
        string? subjectToken,
        string targetToken,
        string? stimulusOverride = null,
        decimal? amountOverride = null)
    {
        RuleSet rules = runner.Rules;
        string normVerb = verb.Trim().ToLowerInvariant();
        ResolvedEntity? subject = string.IsNullOrWhiteSpace(subjectToken)
            ? null
            : ResolveEntityToken(runner, subjectToken, preferInventory: true, allowDice: false);
        ResolvedEntity? target = ResolveEntityToken(runner, targetToken, preferInventory: false, allowDice: false);

        if (target is null)
        {
            return new ExplainResult(
                normVerb,
                subjectToken,
                targetToken,
                WinnerRuleId: null,
                AmbiguousRuleIds: [],
                Candidates: [],
                SelectedPlace: null,
                SelectedArea: runner.State.Area.QualifiedId,
                TargetKind: null,
                ExclusionReason: "not_found",
                ExclusionDetail: $"No target matching '{targetToken}' was found in {runner.State.Area.Name}.",
                MaterialOutcomes: []);
        }

        string selectedPlace = target.Place.Key;
        string selectedArea = target.AreaId ?? runner.State.Area.QualifiedId;
        string targetKind = target.Kind;

        // Measure distance and obstruction up front so both matched and excluded results carry accurate spatial diagnostics.
        (double? distance, bool? obstructed) = MeasureLiveSpatial(runner, target);

        List<CompiledInteractionRule> all = RulesOf(rules);
        Dictionary<string, CompiledInteractionRule> byId = all.ToDictionary(r => r.Id, r => r, StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> overrides = BuildOverrideGraph(rules, all, byId);

        List<CompiledInteractionRule> matchedRules = [];
        List<(CompiledInteractionRule Rule, bool Matched, string Reason, string? ExclusionCode)> rawEval = [];

        foreach (CompiledInteractionRule rule in all)
        {
            if (!MatchesVerb(rule, normVerb))
            {
                continue;
            }

            if ((rule.Subject is null) != string.IsNullOrWhiteSpace(subjectToken))
            {
                rawEval.Add((rule, false, rule.Subject is null ? "rule takes no subject" : "rule requires a subject", "subject_arity"));
                continue;
            }

            if (rule.Subject is not null)
            {
                if (subject is null)
                {
                    rawEval.Add((rule, false, $"subject '{subjectToken}' not found", "subject_not_found"));
                    continue;
                }

                if (!MatchesPattern(rules, rule.Subject, subject))
                {
                    rawEval.Add((rule, false, $"subject '{subject.Name}' did not match rule subject pattern", "subject_mismatch"));
                    continue;
                }
            }

            if (!MatchesPattern(rules, rule.Target, target))
            {
                rawEval.Add((rule, false, $"target '{target.Name}' did not match rule target pattern", "target_mismatch"));
                continue;
            }

            if (rule.IsLoweredInline
                ? !CheckInlineObjectSpatialDryRun(runner, rule, target, out string spatialCode, out string spatialReason)
                : !CheckSpatialConstraintsDryRun(runner, rule.Target, target, out spatialCode, out spatialReason))
            {
                rawEval.Add((rule, false, spatialReason, spatialCode));
                continue;
            }

            if (!EvaluateWhenDryRun(runner, rule, target))
            {
                rawEval.Add((rule, false, "when guard or inline verb availability evaluated false", "when_guard"));
                continue;
            }

            matchedRules.Add(rule);
            rawEval.Add((rule, true, "matched", null));
        }

        List<CompiledInteractionRule> winners = matchedRules
            .Where(c => !matchedRules.Any(o => o.Id != c.Id && OverridesTransitively(overrides, o.Id, c.Id)))
            .ToList();

        string? winnerId = winners.Count == 1 ? winners[0].Id : null;
        List<string> ambiguous = winners.Count > 1 ? winners.Select(w => w.Id).ToList() : [];

        List<ExplainCandidate> candidates = rawEval.Select(item =>
        {
            bool overriddenByWinner = item.Matched && winners.Any(w => w.Id != item.Rule.Id && OverridesTransitively(overrides, w.Id, item.Rule.Id));
            return new ExplainCandidate(
                item.Rule.Id,
                item.Rule.IsLoweredInline,
                item.Matched,
                overriddenByWinner ? $"overridden by {winnerId ?? string.Join(", ", ambiguous)}" : item.Reason,
                item.Rule.Overrides,
                overriddenByWinner);
        }).ToList();

        // Determine primary exclusion reason when no rule won.
        string? exclusionReason = null;
        string? exclusionDetail = null;
        if (winnerId is null && ambiguous.Count == 0)
        {
            (CompiledInteractionRule Rule, bool Matched, string Reason, string? ExclusionCode) spatialOrGuard =
                rawEval.FirstOrDefault(e => e.ExclusionCode is "obstruction" or "reach" or "facing" or "when_guard" or "area");
            if (spatialOrGuard.Rule is not null)
            {
                exclusionReason = spatialOrGuard.ExclusionCode;
                exclusionDetail = spatialOrGuard.Reason;
            }
            else if (string.IsNullOrWhiteSpace(stimulusOverride))
            {
                exclusionReason = "no_matching_rule";
                exclusionDetail = $"No '{normVerb}' rule matched {target.Name} ({selectedPlace}).";
            }
        }

        // Evaluate actual operation recipients, boundary transmission, and material outcomes for winning rule operations
        // and any explicit --stimulus override (matching runtime delivery semantics without mutating state or drawing RNG).
        List<(Definition Stimulus, decimal Amount, string To)> ruleOps = [];
        if (winners.Count == 1)
        {
            ruleOps.AddRange(CollectRuleStimuli(rules, winners[0]));
        }

        Definition? explicitStim = !string.IsNullOrWhiteSpace(stimulusOverride)
            ? rules.Find(SystemicDefinitions.Stimulus, stimulusOverride, out _)
            : null;

        string transmissionStatus = "direct";
        string? transmissionDetail = null;
        List<StimulusEngine.ExplainMaterialOutcome> materialOutcomes = [];

        if (ruleOps.Count > 0)
        {
            foreach ((Definition stim, decimal amount, string to) in ruleOps)
            {
                if (string.Equals(to, "contents", StringComparison.Ordinal))
                {
                    (string cStatus, string? cDetail, List<EntityPlace> allowedChildren, List<StimulusEngine.ExplainTransmissionDecision> cDecisions, HashSet<string> expandedHolders) =
                        StimulusEngine.InspectContentsTransmission(runner, target, stim, amount);
                    transmissionStatus = cStatus;
                    if (cDetail is not null)
                    {
                        transmissionDetail ??= cDetail;
                    }

                    if (allowedChildren.Count == 0 && cStatus is "sealed" or "blocked" or "hook_denied")
                    {
                        if (exclusionReason is null)
                        {
                            exclusionReason = cStatus;
                            exclusionDetail = cDetail;
                        }

                        continue;
                    }

                    foreach (EntityPlace childPlace in allowedChildren)
                    {
                        StimulusEngine.ExplainMaterialOutcome preview = StimulusEngine.PreviewDelivery(
                            runner,
                            stim,
                            amount,
                            childPlace,
                            subject?.Place,
                            skipContentsExposureFor: expandedHolders);
                        List<StimulusEngine.ExplainTransmissionDecision> relevant = cDecisions
                            .Where(d => string.Equals(d.TargetPlace, childPlace.Key, StringComparison.Ordinal)
                                || (!d.Allowed && string.Equals(d.BoundaryPlace, childPlace.Key, StringComparison.Ordinal)))
                            .ToList();
                        if (relevant.Count > 0)
                        {
                            preview = preview with { Transmissions = [.. relevant, .. preview.Transmissions] };
                        }

                        materialOutcomes.Add(preview);
                    }
                }
                else
                {
                    List<EntityPlace> recipients = ResolveOpRecipients(runner, to, subject, target, allowDice: false);
                    foreach (EntityPlace rec in recipients)
                    {
                        StimulusEngine.ExplainMaterialOutcome preview = StimulusEngine.PreviewDelivery(runner, stim, amount, rec, subject?.Place);
                        materialOutcomes.Add(preview);
                    }
                }
            }
        }

        if (explicitStim is not null)
        {
            decimal explicitAmount = amountOverride ?? 1m;
            (string encStatus, string? encDetail, List<StimulusEngine.ExplainTransmissionDecision> encDecisions) =
                StimulusEngine.InspectEnclosingTransmission(runner, target.Place, explicitStim, explicitAmount);
            if (ruleOps.Count == 0)
            {
                transmissionStatus = encStatus;
                transmissionDetail = encDetail;
            }

            if (encStatus is "sealed" or "blocked" or "hook_denied")
            {
                if (exclusionReason is null)
                {
                    exclusionReason = encStatus;
                    exclusionDetail = encDetail;
                }
            }
            else
            {
                StimulusEngine.ExplainMaterialOutcome preview = StimulusEngine.PreviewDelivery(runner, explicitStim, explicitAmount, target.Place, subject?.Place);
                if (encDecisions.Count > 0)
                {
                    preview = preview with { Transmissions = [.. encDecisions, .. preview.Transmissions] };
                }

                materialOutcomes.Add(preview);
            }
        }

        return new ExplainResult(
            normVerb,
            subject is not null ? $"{subject.Name} ({subject.Place.Key})" : subjectToken,
            $"{target.Name} ({selectedPlace})",
            winnerId,
            ambiguous,
            candidates,
            SelectedPlace: selectedPlace,
            SelectedArea: selectedArea,
            TargetKind: targetKind,
            ExclusionReason: exclusionReason,
            ExclusionDetail: exclusionDetail,
            Distance: distance,
            Obstructed: obstructed,
            Transmission: transmissionStatus,
            MaterialOutcomes: materialOutcomes);
    }

    private static List<(Definition Stimulus, decimal Amount, string To)> CollectRuleStimuli(RuleSet rules, CompiledInteractionRule rule)
    {
        List<(Definition Stimulus, decimal Amount, string To)> list = [];
        if (rule.IsLoweredInline || !rule.Owner.Json.TryGetProperty("operations", out JsonElement ops) || ops.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (JsonElement op in ops.EnumerateArray())
        {
            if (op.TryGetProperty("op", out JsonElement opEl)
                && opEl.ValueKind == JsonValueKind.String
                && string.Equals(opEl.GetString(), "deliver_stimulus", StringComparison.Ordinal)
                && op.TryGetProperty("stimulus", out JsonElement sEl)
                && sEl.ValueKind == JsonValueKind.String
                && rules.Find(SystemicDefinitions.Stimulus, sEl.GetString()!, out _, rule.Owner.Module) is Definition stim)
            {
                decimal amt = op.TryGetProperty("amount", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Number
                    ? aEl.GetDecimal()
                    : 1m;
                string to = op.TryGetProperty("to", out JsonElement toEl) && toEl.ValueKind == JsonValueKind.String
                    ? toEl.GetString()!
                    : "target";
                list.Add((stim, amt, to));
            }
        }

        return list;
    }

    private static bool EvaluateWhenDryRun(CampaignRunner runner, CompiledInteractionRule rule, ResolvedEntity target)
    {
        if (rule.IsLoweredInline)
        {
            if (rule.ObjectId is null || rule.Verbs.Count == 0)
            {
                return false;
            }

            if (runner.AreaObjects.ActiveObjectsInArea(rule.Owner, reachableOnly: false, includeConcealed: true)
                    .FirstOrDefault(e => string.Equals(e.Id, rule.ObjectId, StringComparison.OrdinalIgnoreCase)) is not AreaObjects.AreaObjectEntry entry
                || !entry.Json.TryGetProperty("verbs", out JsonElement verbsEl)
                || verbsEl.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            string canonicalVerb = rule.Verbs[0];
            int verbIndex = 0;
            foreach (JsonElement vEntry in verbsEl.EnumerateArray())
            {
                int currentIdx = verbIndex++;
                if (!vEntry.TryGetProperty("verb", out JsonElement vEl)
                    || vEl.ValueKind != JsonValueKind.String
                    || !string.Equals(vEl.GetString()!.Trim(), canonicalVerb, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string rulePath = $"$.objects[{entry.Index}].verbs[{currentIdx}]";
                if (!runner.AreaObjects.IsVerbRuleActive(rule.Owner, entry, currentIdx, vEntry, rulePath))
                {
                    continue;
                }

                Definition? reqItem = vEntry.TryGetProperty("requires_item", out _)
                    ? runner.Rules.TryReference(rule.Owner, $"{rulePath}.requires_item")
                    : null;
                Definition? reqSpell = vEntry.TryGetProperty("requires_spell", out _)
                    ? runner.Rules.TryReference(rule.Owner, $"{rulePath}.requires_spell")
                    : null;
                (bool available, _) = runner.AreaObjects.EvaluateVerbAvailability(reqItem, reqSpell);
                if (available)
                {
                    return true;
                }
            }

            return false;
        }

        if (!rule.HasWhen || !rule.Owner.Json.TryGetProperty("when", out _))
        {
            return true;
        }

        try
        {
            return runner.IsTrue(rule.Owner, "$.when", StimulusEngine.ResolveScopeArea(runner, target));
        }
        catch
        {
            return false;
        }
    }

    private static (double? Distance, bool? Obstructed) MeasureLiveSpatial(CampaignRunner runner, ResolvedEntity target)
    {
        if (target.AreaId is null || !string.Equals(target.AreaId, runner.State.Area.QualifiedId, StringComparison.Ordinal))
        {
            return (null, null);
        }

        if (ContinuousAreaConfig.IsContinuous(runner.State.Area)
            && ContinuousWorldDomain.Find(runner.State.Domains) is ContinuousPoseState pose)
        {
            Definition area = runner.State.Area;
            ContinuousAreaConfig config = ContinuousAreaConfig.Read(area);
            SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);
            CampaignContext ctx = new(runner, null, []);
            WorldTarget wt = runner.Rules.Domains.ResolveTarget(ctx, target.Place.Key)
                ?? CoreTargetHelpers.WrapResolved(target);
            if (wt.Position is null)
            {
                return (null, null);
            }

            double dist3d = Math.Round(ContinuousSpatialTargeting.DistanceToTarget(eye, wt), 4);
            bool hasSight = ContinuousSpatialTargeting.HasSight(runner, area, eye, wt);
            return (dist3d, !hasSight);
        }

        if (target.X is int tx && target.Y is int ty)
        {
            int dist = Math.Abs(tx - runner.State.X) + Math.Abs(ty - runner.State.Y);
            bool hasSight = dist == 0 || HasLineOfSight(runner, runner.State.Area, runner.State.X, runner.State.Y, tx, ty);
            return (dist, !hasSight);
        }

        return (null, null);
    }

    /// <summary>
    /// Applies the exact reach and line-of-sight rules of <see cref="AreaObjects.ActiveObjectsInArea"/>
    /// to lowered inline object verbs during dry-run explain so explain never reports an inline winner
    /// that runtime refuses as out of reach or obstructed (R12000-11).
    /// </summary>
    private static bool CheckInlineObjectSpatialDryRun(
        CampaignRunner runner,
        CompiledInteractionRule rule,
        ResolvedEntity target,
        out string code,
        out string reason)
    {
        code = "";
        reason = "";
        Definition area = runner.State.Area;
        if (!string.Equals(rule.Owner.QualifiedId, area.QualifiedId, StringComparison.Ordinal)
            || !string.Equals(target.AreaId, area.QualifiedId, StringComparison.Ordinal))
        {
            code = "area";
            reason = $"{target.Name} is not in {area.Name}.";
            return false;
        }

        if (ContinuousAreaConfig.IsContinuous(area)
            && ContinuousWorldDomain.Find(runner.State.Domains) is ContinuousPoseState pose)
        {
            ContinuousAreaConfig config = ContinuousAreaConfig.Read(area);
            ContinuousReticleConfig reticle = config.Reticle ?? ContinuousReticleConfig.Default;
            SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);
            CampaignContext ctx = new(runner, null, []);
            WorldTarget wt = runner.Rules.Domains.ResolveTarget(ctx, target.Place.Key)
                ?? CoreTargetHelpers.WrapResolved(target);
            if (wt.Position is null)
            {
                code = "area";
                reason = $"{target.Name} has no spatial position in {area.Name}.";
                return false;
            }

            double dist3d = ContinuousSpatialTargeting.DistanceToTarget(eye, wt);
            if (dist3d > reticle.Reach + 1e-6)
            {
                code = "reach";
                reason = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{target.Name} is out of reach (distance {dist3d:F2}u, reach {reticle.Reach:0.##}).");
                return false;
            }

            if (!ContinuousSpatialTargeting.HasSight(runner, area, eye, wt))
            {
                code = "obstruction";
                reason = $"Line of sight to {target.Name} is obstructed.";
                return false;
            }

            return true;
        }

        if (target.X is not int ox || target.Y is not int oy)
        {
            code = "area";
            reason = $"{target.Name} is not in {area.Name}.";
            return false;
        }

        int px = runner.State.X;
        int py = runner.State.Y;
        int dist = Math.Abs(ox - px) + Math.Abs(oy - py);
        if (dist == 0)
        {
            return true;
        }

        if (dist > 1)
        {
            code = "reach";
            reason = $"{target.Name} is out of reach (distance {dist}, reach 1).";
            return false;
        }

        AreaMap map = runner.Grid.Map(area);
        Facing dir = ox > px ? Facing.East
            : ox < px ? Facing.West
            : oy > py ? Facing.South
            : Facing.North;
        if (runner.Grid.EdgeFor(map, px, py, dir) != Edge.Open)
        {
            code = "obstruction";
            reason = $"A wall or closed barrier blocks access to {target.Name}.";
            return false;
        }

        return true;
    }

    private static bool CheckSpatialConstraintsDryRun(
        CampaignRunner runner,
        EntityPattern pattern,
        ResolvedEntity target,
        out string code,
        out string reason)
    {
        code = "";
        reason = "";
        if (pattern.Reach is null && !pattern.Facing && !pattern.Los)
        {
            return true;
        }

        if (target.AreaId is null
            || !string.Equals(target.AreaId, runner.State.Area.QualifiedId, StringComparison.Ordinal))
        {
            code = "area";
            reason = $"{target.Name} is not in {runner.State.Area.Name}.";
            return false;
        }

        if (ContinuousAreaConfig.IsContinuous(runner.State.Area)
            && ContinuousWorldDomain.Find(runner.State.Domains) is ContinuousPoseState pose)
        {
            Definition area = runner.State.Area;
            ContinuousAreaConfig config = ContinuousAreaConfig.Read(area);
            SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);
            CampaignContext ctx = new(runner, null, []);
            WorldTarget wt = runner.Rules.Domains.ResolveTarget(ctx, target.Place.Key)
                ?? CoreTargetHelpers.WrapResolved(target);
            if (wt.Position is null)
            {
                code = "area";
                reason = $"{target.Name} has no spatial position in {area.Name}.";
                return false;
            }

            double dist3d = ContinuousSpatialTargeting.DistanceToTarget(eye, wt);
            if (pattern.Reach is double contReach && dist3d > contReach + 1e-6)
            {
                code = "reach";
                reason = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{target.Name} is out of reach (distance {dist3d:F2}u, reach {contReach:0.##}).");
                return false;
            }

            if (pattern.Facing && dist3d > 0.15)
            {
                ContinuousSpatialTargeting.TargetBounds bounds = ContinuousSpatialTargeting.BoundsOf(wt);
                double fdx = bounds.Center.X - eye.X;
                double fdy = bounds.Center.Y - eye.Y;
                double hDist = Math.Sqrt((fdx * fdx) + (fdy * fdy));
                if (hDist > 1e-4)
                {
                    double targetYaw = Math.Atan2(fdx, -fdy) * (180.0 / Math.PI);
                    double delta = (targetYaw - pose.Yaw) % 360.0;
                    if (delta > 180.0) delta -= 360.0;
                    if (delta < -180.0) delta += 360.0;
                    if (Math.Abs(delta) > 65.0)
                    {
                        code = "facing";
                        reason = $"Not facing toward {target.Name}.";
                        return false;
                    }
                }
            }

            if (pattern.Los && !ContinuousSpatialTargeting.HasSight(runner, area, eye, wt))
            {
                code = "obstruction";
                reason = $"Line of sight to {target.Name} is obstructed.";
                return false;
            }

            return true;
        }

        if (target.X is not int tx || target.Y is not int ty)
        {
            code = "area";
            reason = $"{target.Name} is not in {runner.State.Area.Name}.";
            return false;
        }

        int px = runner.State.X;
        int py = runner.State.Y;
        int dx = tx - px;
        int dy = ty - py;
        int dist = Math.Abs(dx) + Math.Abs(dy);

        if (pattern.Reach is double reach && dist > reach + 1e-6)
        {
            code = "reach";
            reason = $"{target.Name} is out of reach (distance {dist}, reach {reach:0.##}).";
            return false;
        }

        if (pattern.Facing && dist > 0)
        {
            (int fx, int fy) = Facings.Step(runner.State.Facing);
            int forward = dx * fx + dy * fy;
            int lateral = Math.Abs(dx * fy - dy * fx);
            if (forward <= 0 || forward < lateral)
            {
                code = "facing";
                reason = $"Not facing toward {target.Name}.";
                return false;
            }
        }

        if (pattern.Los && dist > 0 && !HasLineOfSight(runner, runner.State.Area, px, py, tx, ty))
        {
            code = "obstruction";
            reason = $"Line of sight to {target.Name} is obstructed.";
            return false;
        }

        return true;
    }

    /// <summary>Builds the Stimuli × (Materials + Conditions) matrix with every blank cell explicitly visible.</summary>
    public static InteractionMatrix BuildMatrix(RuleSet rules)
    {
        List<Definition> stimuli = rules.OfType(SystemicDefinitions.Stimulus)
            .OrderBy(s => s.QualifiedId, StringComparer.Ordinal)
            .ToList();
        List<string> stimIds = stimuli.Select(s => s.Id).ToList();
        List<MatrixRow> rows = [];
        int blank = 0;
        int total = 0;

        foreach (Definition mat in rules.OfType(SystemicDefinitions.Material).OrderBy(m => m.QualifiedId, StringComparer.Ordinal))
        {
            Dictionary<string, string> cells = new(StringComparer.Ordinal);
            List<MaterialCatchSpec> catches = SystemicDefinitions.CatchesOf(mat);
            foreach (Definition stim in stimuli)
            {
                total++;
                List<string> entries = catches
                    .Where(c => rules.Find(SystemicDefinitions.Stimulus, c.StimulusRef, out _, mat.Module) == stim)
                    .OrderBy(c => c.AtLeast)
                    .Select(c => c.AccumulateConditionRef is not null
                        ? $">={c.AtLeast}: +{c.AccumulateConditionRef}@{c.AccumulateAt}->{c.TransformTo ?? c.AccumulateBecomesRef ?? "done"}"
                        : $">={c.AtLeast}: {c.BecomesRef ?? c.TransformTo ?? "effect"}")
                    .ToList();
                if (entries.Count == 0)
                {
                    blank++;
                    cells[stim.Id] = "";
                }
                else
                {
                    cells[stim.Id] = string.Join("; ", entries);
                }
            }

            string tag = mat.Json.GetProperty("tag").GetString()!;
            rows.Add(new MatrixRow("material", mat.QualifiedId, $"tag:{tag}", null, cells));
        }

        foreach (Definition cond in rules.OfType(DefinitionTypes.Condition).OrderBy(c => c.QualifiedId, StringComparer.Ordinal))
        {
            string? slot = ActiveCondition.ConditionSlotOf(cond);
            List<ConditionEndSpec> ends = SystemicDefinitions.EndsOf(cond);
            List<Modifier> dmgMods = rules.ModifiersOf(cond).Where(m => m.DamageType is not null).ToList();
            if (slot is null && ends.Count == 0 && dmgMods.Count == 0 && SystemicDefinitions.EmitsOf(cond).Count == 0)
            {
                continue;
            }

            Dictionary<string, string> cells = new(StringComparer.Ordinal);
            foreach (Definition stim in stimuli)
            {
                total++;
                List<string> parts = [];
                foreach (Modifier mod in dmgMods.Where(m => m.DamageType == stim.Id || m.DamageType == "all"))
                {
                    if (mod.Multiplier is not null)
                    {
                        parts.Add($"x{mod.Multiplier.Text}");
                    }

                    if (mod.Value is not null)
                    {
                        parts.Add($"{mod.Value.Text}");
                    }
                }

                foreach (ConditionEndSpec end in ends.Where(e => rules.Find(SystemicDefinitions.Stimulus, e.StimulusRef, out _, cond.Module) == stim).OrderBy(e => e.AtLeast))
                {
                    parts.Add($">={end.AtLeast}: ->{end.BecomesRef ?? end.TransformTo ?? "end"}");
                }

                if (parts.Count == 0)
                {
                    blank++;
                    cells[stim.Id] = "";
                }
                else
                {
                    cells[stim.Id] = string.Join(", ", parts);
                }
            }

            rows.Add(new MatrixRow("condition", cond.QualifiedId, cond.Name, slot, cells));
        }

        return new InteractionMatrix(stimIds, rows, blank, total);
    }

    private static void ExecuteRule(
        CampaignRunner runner,
        CompiledInteractionRule rule,
        string verb,
        ResolvedEntity? subject,
        ResolvedEntity target,
        DiceRoller dice,
        ConditionClockIndex index,
        List<PlayFact> facts,
        IReadOnlyDictionary<string, Func<InteractionHandlerContext, string?>>? tsHandlers)
    {
        long nowMs = StimulusEngine.CurrentGameMs(runner);

        // Pre-check any spend_charge ops before running any side effects or narration.
        if (rule.Owner.Json.TryGetProperty("operations", out JsonElement preOps) && preOps.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement opEl in preOps.EnumerateArray())
            {
                if (opEl.ValueKind != JsonValueKind.Object
                    || !opEl.TryGetProperty("op", out JsonElement opNameEl)
                    || opNameEl.GetString() != "spend_charge")
                {
                    continue;
                }

                string chargeTo = opEl.TryGetProperty("to", out JsonElement toEl) && toEl.ValueKind == JsonValueKind.String
                    ? toEl.GetString()!
                    : (subject is not null ? "subject" : "target");
                int cost = opEl.TryGetProperty("amount", out JsonElement amtEl) && amtEl.ValueKind == JsonValueKind.Number
                    ? Math.Max(1, amtEl.GetInt32())
                    : 1;
                List<EntityPlace> chargeRecipients = ResolveOpRecipients(runner, chargeTo, subject, target);
                if (chargeRecipients.Count == 0)
                {
                    facts.Add(new RefusedFact("Nothing to spend a charge from."));
                    return;
                }

                foreach (EntityPlace rec in chargeRecipients)
                {
                    ResolvedEntity? holder = StimulusEngine.Resolve(runner, rec);
                    if (holder?.ItemCopy is not ItemCopy copy || copy.Charges is not int current)
                    {
                        facts.Add(new RefusedFact($"{holder?.Name ?? "That"} has no charges."));
                        return;
                    }

                    if (current < cost)
                    {
                        facts.Add(new RefusedFact(current <= 0
                            ? $"{holder.Name} has no charges left."
                            : $"{holder.Name} has only {current} charge{(current == 1 ? "" : "s")} left (needs {cost})."));
                        return;
                    }
                }
            }
        }

        string actorName = runner.State.Party.FirstOrDefault()?.Name ?? "Party";

        string? renderedText = rule.Text is null
            ? null
            : rule.Text
                .Replace("{subject.name}", subject?.Name ?? "", StringComparison.Ordinal)
                .Replace("{target.name}", target.Name, StringComparison.Ordinal)
                .Replace("{actor.name}", actorName, StringComparison.Ordinal);

        facts.Add(new InteractionRuleFact(rule.Id, verb, subject?.Name, target.Name, renderedText));

        bool hasAuthoredEffects = false;
        if (rule.Owner.Json.TryGetProperty("operations", out JsonElement ops) && ops.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement opEl in ops.EnumerateArray())
            {
                if (opEl.TryGetProperty("op", out JsonElement opKind)
                    && opKind.ValueKind == JsonValueKind.String
                    && !string.Equals(opKind.GetString(), "text", StringComparison.Ordinal))
                {
                    hasAuthoredEffects = true;
                }

                ExecuteInteractionOp(runner, rule.Owner, opEl, subject, target, nowMs, dice, index, facts);
            }
        }

        if (rule.HandlerId is string handlerId)
        {
            if (tsHandlers is not null && tsHandlers.TryGetValue(handlerId, out Func<InteractionHandlerContext, string?>? handler))
            {
                InteractionHandlerContext ctx = new(runner, verb, subject, target, nowMs, dice, index, facts);
                if (handler(ctx) is string extraText && !string.IsNullOrWhiteSpace(extraText))
                {
                    facts.Add(new TextFact(extraText));
                }
            }
            else if (runner.Rules.Domains.HookPoints.Contains(SystemicHooks.InteractionHandle))
            {
                string targetToken = target.Place.Kind == EntityPlaceKind.Tile
                    ? $"tile:{target.Place.X},{target.Place.Y}"
                    : target.Place.TargetId ?? target.Name;
                InteractionHandleQuery query = new(
                    handlerId,
                    rule.Id,
                    verb,
                    subject?.Place.TargetId ?? subject?.Name,
                    targetToken,
                    target.Kind,
                    nowMs);
                CampaignContext campaignContext = new(runner, dice, facts);
                bool claimed = runner.Rules.Domains.TryAsk(SystemicHooks.InteractionHandle, campaignContext, query, out InteractionHandleAnswer? handleAnswer);
                if (claimed && handleAnswer is null)
                {
                    // An accepted two-phase interaction.handle hook failed (ScriptFailedFact already emitted,
                    // queued effects discarded). Preserve the subject when no authored gameplay effects ran
                    // (including narration-only `text` ops), but still consume it when authored effects did run.
                    if (!hasAuthoredEffects)
                    {
                        return;
                    }
                }
                else if (handleAnswer?.Text is string scriptText
                    && !string.IsNullOrWhiteSpace(scriptText))
                {
                    facts.Add(new TextFact(scriptText));
                }
            }
        }

        if (rule.ConsumeSubject && subject is not null)
        {
            ConsumeItemAtPlace(runner, subject.Place, index);
        }
    }

    private static void ExecuteInteractionOp(
        CampaignRunner runner,
        Definition owner,
        JsonElement opEl,
        ResolvedEntity? subject,
        ResolvedEntity target,
        long nowMs,
        DiceRoller dice,
        ConditionClockIndex index,
        List<PlayFact> facts)
    {
        string op = opEl.GetProperty("op").GetString()!;
        string defaultTo = op == "spend_charge" && subject is not null ? "subject" : "target";
        string to = opEl.TryGetProperty("to", out JsonElement toEl) && toEl.ValueKind == JsonValueKind.String ? toEl.GetString()! : defaultTo;
        List<EntityPlace> recipients = ResolveOpRecipients(runner, to, subject, target);

        switch (op)
        {
            case "deliver_stimulus":
            {
                if (!opEl.TryGetProperty("stimulus", out JsonElement sEl) || sEl.ValueKind != JsonValueKind.String
                    || !opEl.TryGetProperty("amount", out JsonElement aEl) || aEl.ValueKind != JsonValueKind.Number
                    || runner.Rules.Find(SystemicDefinitions.Stimulus, sEl.GetString()!, out _, owner.Module) is not Definition stim)
                {
                    break;
                }

                decimal amount = aEl.GetDecimal();
                HashSet<string>? expandedContentsHolders = to == "contents" ? new HashSet<string>(StringComparer.Ordinal) : null;
                List<EntityPlace> stimRecipients = to == "contents"
                    ? StimulusEngine.ResolveEmissionTargets(runner, target, "contents", null, stim, amount, nowMs, dice, facts, expandedContentsHolders)
                    : recipients;
                HashSet<string> batchVisited = new(StringComparer.Ordinal);
                foreach (EntityPlace rec in stimRecipients)
                {
                    StimulusEngine.DeliverStimulusCore(
                        runner,
                        stim,
                        amount,
                        rec,
                        subject?.Place,
                        nowMs,
                        dice,
                        index,
                        facts,
                        applyCreatureTrackDamage: true,
                        batchVisited,
                        expandedContentsHolders);
                }

                break;
            }

            case "apply_condition":
            {
                if (!opEl.TryGetProperty("condition", out JsonElement cEl) || cEl.ValueKind != JsonValueKind.String
                    || runner.Rules.Find(DefinitionTypes.Condition, cEl.GetString()!, out _, owner.Module) is not Definition cond)
                {
                    break;
                }

                long? durMs = SystemicDefinitions.ReadDurationMs(opEl);
                Dictionary<string, decimal>? vals = null;
                if (opEl.TryGetProperty("values", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Object)
                {
                    vals = new Dictionary<string, decimal>(StringComparer.Ordinal);
                    foreach (JsonProperty kv in vEl.EnumerateObject())
                    {
                        if (kv.Value.ValueKind == JsonValueKind.Number)
                        {
                            vals[kv.Name] = kv.Value.GetDecimal();
                        }
                    }
                }

                foreach (EntityPlace rec in recipients)
                {
                    StimulusEngine.ApplyCondition(runner, rec, cond, nowMs, durMs, vals, index, facts, $"interaction:{owner.Id}");
                }

                break;
            }

            case "remove_condition":
            {
                if (!opEl.TryGetProperty("condition", out JsonElement cEl) || cEl.ValueKind != JsonValueKind.String
                    || runner.Rules.Find(DefinitionTypes.Condition, cEl.GetString()!, out _, owner.Module) is not Definition cond)
                {
                    break;
                }

                foreach (EntityPlace rec in recipients)
                {
                    StimulusEngine.RemoveCondition(runner, rec, cond, index, facts, $"interaction:{owner.Id}");
                }

                break;
            }

            case "transform_item":
            {
                if (!opEl.TryGetProperty("item", out JsonElement itemEl) || itemEl.ValueKind != JsonValueKind.String)
                {
                    break;
                }

                string nextId = itemEl.GetString()!;
                foreach (EntityPlace rec in recipients)
                {
                    if (StimulusEngine.Resolve(runner, rec) is ResolvedEntity holder && holder.TransformInto?.Invoke(nextId) == true)
                    {
                        index.Remove(rec);
                        facts.Add(new ConditionTransitionFact(rec.Key, holder.Name, null, null, nextId, $"interaction:{owner.Id}"));
                    }
                }

                break;
            }

            case "remove_object":
            {
                foreach (EntityPlace rec in recipients)
                {
                    if (StimulusEngine.Resolve(runner, rec) is ResolvedEntity holder && holder.ObjectState is WorldObjectState os)
                    {
                        os.Removed = true;
                        os.ActiveConditions.Clear();
                        if (rec.Kind == EntityPlaceKind.AreaObject && rec.AreaId is string removedArea && rec.TargetId is string removedId)
                        {
                            runner.Board.RemoveByKey(BoardObjects.KeyOf(removedArea, removedId), facts);
                        }

                        if (os.Lit == true)
                        {
                            os.Lit = false;
                        }

                        index.Remove(rec);
                        facts.Add(new ConditionTransitionFact(rec.Key, holder.Name, null, null, null, $"removed:{owner.Id}"));
                    }
                }

                break;
            }

            case "put_in_container":
            {
                // Moves subject item copy into target area object's container contents (`WorldObjectState.Contents`).
                if (subject?.ItemCopy is not ItemCopy copy || target.ObjectState is null)
                {
                    break;
                }

                target.ObjectState.Contents ??= [];
                target.ObjectState.Contents.Add(copy);
                target.CommitObjectState?.Invoke();
                int newIdx = target.ObjectState.Contents.Count - 1;
                EntityPlace newPlace = EntityPlace.ObjectItem(target.Place.AreaId!, target.Place.TargetId!, newIdx);
                ConsumeItemAtPlace(runner, subject.Place, index);
                index.Update(newPlace, copy.CopyConditionSet());
                break;
            }

            case "take_from_container":
            {
                if (target.ObjectState?.Contents is not List<ItemCopy> contents || contents.Count == 0)
                {
                    break;
                }

                int takeIdx = contents.Count - 1;
                if (opEl.TryGetProperty("place", out JsonElement placeEl) && placeEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(placeEl.GetString()))
                {
                    if (!EntityPlace.TryParse(placeEl.GetString()!, out EntityPlace? parsed)
                        || parsed is not { Kind: EntityPlaceKind.ObjectItem, ContainerPath.Count: 0 }
                        || !string.Equals(parsed.AreaId, target.Place.AreaId, StringComparison.Ordinal)
                        || !string.Equals(parsed.TargetId, target.Place.TargetId, StringComparison.Ordinal)
                        || parsed.Index < 0
                        || parsed.Index >= contents.Count)
                    {
                        facts.Add(new RefusedFact($"No item copy was found at place '{placeEl.GetString()}'."));
                        break;
                    }

                    takeIdx = parsed.Index;
                }

                ItemCopy taken = contents[takeIdx];
                contents.RemoveAt(takeIdx);
                target.CommitObjectState?.Invoke();
                runner.Packs.Stow(runner.State, taken);
                // Shifting surviving container entries (indices > takeIdx) invalidates cached EntityPlace indices.
                index.MarkDirty();
                facts.Add(new TextFact($"Took {taken.DisplayName} from {target.Name}."));
                break;
            }

            case "set_state":
            {
                if (!opEl.TryGetProperty("key", out JsonElement kEl) || kEl.ValueKind != JsonValueKind.String
                    || !opEl.TryGetProperty("value", out JsonElement vEl))
                {
                    break;
                }

                string k = kEl.GetString()!;
                string vText = vEl.ValueKind == JsonValueKind.String ? vEl.GetString()! : vEl.GetRawText();
                foreach (EntityPlace rec in recipients)
                {
                    ResolvedEntity? holder = StimulusEngine.Resolve(runner, rec);
                    if (holder?.ItemCopy is not null && holder.UpdateItemCopy is not null)
                    {
                        holder.UpdateItemCopy(copy => ApplyItemState(copy, k, vEl));
                    }
                    else if (holder?.ObjectState is WorldObjectState os)
                    {
                        os.Values[k] = vText;
                        holder.CommitObjectState?.Invoke();
                    }
                }

                break;
            }

            case "set_item_state":
            {
                if (!opEl.TryGetProperty("key", out JsonElement kEl) || kEl.ValueKind != JsonValueKind.String
                    || !opEl.TryGetProperty("value", out JsonElement vEl))
                {
                    break;
                }

                string k = kEl.GetString()!;
                foreach (EntityPlace rec in recipients)
                {
                    if (StimulusEngine.Resolve(runner, rec) is ResolvedEntity holder
                        && holder.ItemCopy is not null
                        && holder.UpdateItemCopy is not null)
                    {
                        holder.UpdateItemCopy(copy => ApplyItemState(copy, k, vEl));
                    }
                }

                break;
            }

            case "spend_charge":
            {
                int cost = opEl.TryGetProperty("amount", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Number
                    ? Math.Max(1, aEl.GetInt32())
                    : 1;
                string? emptyTransformTo = opEl.TryGetProperty("empty_transform_to", out JsonElement etEl) && etEl.ValueKind == JsonValueKind.String
                    ? etEl.GetString()
                    : null;
                bool consumeWhenEmpty = opEl.TryGetProperty("consume_when_empty", out JsonElement ceEl) && ceEl.ValueKind == JsonValueKind.True;

                foreach (EntityPlace rec in recipients)
                {
                    if (StimulusEngine.Resolve(runner, rec) is not ResolvedEntity holder
                        || holder.ItemCopy is not ItemCopy copy
                        || copy.Charges is not int current)
                    {
                        continue;
                    }

                    int remaining = Math.Max(0, current - cost);
                    if (remaining == 0 && emptyTransformTo is not null && holder.TransformInto?.Invoke(emptyTransformTo) == true)
                    {
                        index.Remove(rec);
                        facts.Add(new ConditionTransitionFact(rec.Key, holder.Name, null, null, emptyTransformTo, $"spend_charge:{owner.Id}"));
                    }
                    else if (remaining == 0 && consumeWhenEmpty)
                    {
                        ConsumeItemAtPlace(runner, rec, index);
                    }
                    else
                    {
                        holder.UpdateItemCopy?.Invoke(c => c.WithCharges(remaining));
                    }
                }

                break;
            }

            case "set_var":
            {
                string? varRef = opEl.TryGetProperty("key", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String
                    ? kEl.GetString()
                    : (opEl.TryGetProperty("variable", out JsonElement vrEl) && vrEl.ValueKind == JsonValueKind.String ? vrEl.GetString() : null);
                if (varRef is null || !opEl.TryGetProperty("value", out JsonElement vEl))
                {
                    break;
                }

                if (runner.Rules.Find(DefinitionTypes.Variable, varRef, out _, owner.Module) is Definition varDef
                    && TryCoerceVariableValue(varDef, vEl, out Value parsed))
                {
                    runner.SetVariable(varDef, parsed, facts);
                }

                break;
            }

            case "event":
            {
                if (opEl.TryGetProperty("event", out JsonElement eEl) && eEl.ValueKind == JsonValueKind.String
                    && runner.Rules.Find(DefinitionTypes.Event, eEl.GetString()!, out _, owner.Module) is Definition evtDef)
                {
                    runner.Chain.Run(evtDef, dice, facts);
                }

                break;
            }

            case "set_lock":
            {
                if (!opEl.TryGetProperty("locked", out JsonElement lEl) || lEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    break;
                }

                foreach (EntityPlace rec in recipients)
                {
                    if (StimulusEngine.Resolve(runner, rec) is ResolvedEntity holder && holder.ObjectState is WorldObjectState os)
                    {
                        os.Locked = lEl.GetBoolean();
                        holder.CommitObjectState?.Invoke();
                    }
                }

                break;
            }

            case "give_item":
            {
                if (opEl.TryGetProperty("item", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.String
                    && runner.Rules.Find(DefinitionTypes.Item, iEl.GetString()!, out _, owner.Module) is Definition itemDef)
                {
                    int count = opEl.TryGetProperty("count", out JsonElement cntEl) && cntEl.ValueKind == JsonValueKind.Number ? Math.Max(1, cntEl.GetInt32()) : 1;
                    for (int i = 0; i < count; i++)
                    {
                        runner.Packs.Stow(runner.State, itemDef);
                    }
                }

                break;
            }

            case "take_item":
            {
                if (opEl.TryGetProperty("item", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.String
                    && runner.Rules.Find(DefinitionTypes.Item, iEl.GetString()!, out _, owner.Module) is Definition itemDef)
                {
                    int count = opEl.TryGetProperty("count", out JsonElement cntEl) && cntEl.ValueKind == JsonValueKind.Number ? Math.Max(1, cntEl.GetInt32()) : 1;
                    if (PackRules.Take(runner.State, itemDef, count) is string refused)
                    {
                        facts.Add(new RefusedFact(refused));
                    }
                }

                break;
            }

            case "text":
            {
                if (opEl.TryGetProperty("text", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String)
                {
                    facts.Add(new TextFact(tEl.GetString()!));
                }

                break;
            }
        }
    }

    internal static ResolvedEntity? ResolveEntityToken(CampaignRunner runner, string rawToken, bool preferInventory, bool allowDice = true)
    {
        string token = rawToken.Trim();
        if (token.Length == 0)
        {
            return null;
        }

        // Exact opaque place key owned by any registered IWorldTargetProvider (e.g. worn:tale.ada:light:0,
        // stash:party.1:0, vault:0, object:area@id, tile:area@x,y, actor:area@id, beacon:mod:id).
        // Never falls back to name/alias matching so selecting one copy/target never silently mutates another.
        if (EntityPlace.TryParse(token, out EntityPlace? parsedPlace) && parsedPlace is not null)
        {
            return StimulusEngine.Resolve(runner, parsedPlace.Key, allowDice);
        }

        if (runner.Rules.Domains.HasTargetPrefix(token)
            && !IsShortGridTileCoord(token))
        {
            return StimulusEngine.Resolve(runner, token, allowDice);
        }

        // Explicit short tile coordinates in the active area: "tile:3,4" or "3,4"
        string coordStr = token.StartsWith("tile:", StringComparison.OrdinalIgnoreCase) ? token[5..] : token;
        int comma = coordStr.IndexOf(',');
        if (comma > 0 && int.TryParse(coordStr[..comma], out int tx) && int.TryParse(coordStr[(comma + 1)..], out int ty))
        {
            return StimulusEngine.Resolve(runner, EntityPlace.Tile(runner.State.Area.QualifiedId, tx, ty).Key, allowDice);
        }

        if (string.Equals(token, "self", StringComparison.OrdinalIgnoreCase)
            || string.Equals(token, "me", StringComparison.OrdinalIgnoreCase)
            || string.Equals(token, "party", StringComparison.OrdinalIgnoreCase))
        {
            return runner.State.Party.Count > 0 ? StimulusEngine.Resolve(runner, EntityPlace.PartyMember(runner.State.Party[0].Id).Key, allowDice) : null;
        }

        if (preferInventory)
        {
            if (FindCarriedItem(runner, token, allowDice) is ResolvedEntity carried)
            {
                return carried;
            }
        }

        // Unified spatial lookup across all registered IWorldTargetProviders in the active area:
        // objects, live actors (including moved/visiting), tactical bodies/members, floor items, and SDK targets (e.g. beacons).
        // Precedence: object > character (the party first, being nearest) > actor > body > other > floor item; within each group exact ID wins immediately,
        // and shared names/aliases break ties by nearest distance to the party.
        Definition area = runner.State.Area;
        bool continuous = ContinuousWorldDomain.IsActive(runner.State);
        (double partyX, double partyY, double partyZ) = PartyPosition(runner);
        CampaignContext ctx = new(runner, allowDice ? new DiceRoller(Kernel.Random.DeterministicRandom.Shared, runner.State.Seed, "target.token") : null, []);
        IReadOnlyList<WorldTarget> spatial = runner.Rules.Domains.EnumerateSpatialTargets(ctx, area.QualifiedId);

        static int MatchRank(WorldTarget t, string tok)
        {
            if (t.LocalId is not null && string.Equals(t.LocalId, tok, StringComparison.OrdinalIgnoreCase))
            {
                return 3;
            }

            if (t.DefinitionId is not null && string.Equals(t.DefinitionId, tok, StringComparison.OrdinalIgnoreCase))
            {
                return 3;
            }

            if (string.Equals(t.Name, tok, StringComparison.OrdinalIgnoreCase))
            {
                return 2;
            }

            if (t.Aliases.Any(a => string.Equals(a, tok, StringComparison.OrdinalIgnoreCase)))
            {
                return 1;
            }

            return 0;
        }

        static int KindPriority(string kind) => kind switch
        {
            "object" => 0,
            CharacterTargetProvider.Kind => 1,
            "actor" => 2,
            "body" => 4,
            "item" => 6,
            _ => 5,
        };

        WorldTarget? best = null;
        int bestPriority = int.MaxValue;
        int bestRank = 0;
        double bestDistSq = double.MaxValue;
        foreach (WorldTarget candidate in spatial)
        {
            if (candidate.Kind == "item" || candidate.Concealed)
            {
                // Floor items at the party's cell are checked after carried items below to preserve inventory precedence;
                // concealed objects stay hidden from player text-token targeting until revealed.
                continue;
            }

            int rank = MatchRank(candidate, token);
            if (rank == 0)
            {
                continue;
            }

            int priority = KindPriority(candidate.Kind);
            double cx = candidate.Position is WorldPoint pt ? pt.X + (continuous ? 0.0 : 0.5) : partyX;
            double cy = candidate.Position is WorldPoint pt2 ? pt2.Y + (continuous ? 0.0 : 0.5) : partyY;
            double cz = candidate.Position is WorldPoint pt3 && continuous ? pt3.Z : partyZ;
            double dx = cx - partyX;
            double dy = cy - partyY;
            double dz = cz - partyZ;
            double distSq = (dx * dx) + (dy * dy) + (dz * dz);

            if (best is null
                || priority < bestPriority
                || (priority == bestPriority && rank == 3 && bestRank < 3)
                || (priority == bestPriority && (rank == 3) == (bestRank == 3)
                    && (distSq < bestDistSq - 1e-6 || (Math.Abs(distSq - bestDistSq) <= 1e-6 && rank > bestRank))))
            {
                best = candidate;
                bestPriority = priority;
                bestRank = rank;
                bestDistSq = distSq;
            }
        }

        if (best is not null)
        {
            return StimulusEngine.FromWorldTarget(runner, best);
        }

        if (!preferInventory && FindCarriedItem(runner, token, allowDice) is ResolvedEntity carriedFallback)
        {
            return carriedFallback;
        }

        // Floor items at current cell (or within 3D reach in continuous areas, from unified spatial targets)
        double continuousFloorReach = continuous
            ? (ContinuousAreaConfig.Read(area).Reticle ?? ContinuousReticleConfig.Default).Reach
            : 0.0;
        SpatialVec3 partyPoint = new(partyX, partyY, partyZ);
        foreach (WorldTarget floorTarget in spatial)
        {
            if (floorTarget.Kind == "item"
                && floorTarget.OwnerPayload is ResolvedEntity { ItemCopy: ItemCopy copy } floorEntity
                && ItemMatchesToken(copy, token))
            {
                bool near = continuous
                    ? ContinuousSpatialTargeting.DistanceToTarget(partyPoint, floorTarget) <= continuousFloorReach + 1e-6
                    : floorEntity.X == runner.State.X && floorEntity.Y == runner.State.Y;
                if (near)
                {
                    return floorEntity;
                }
            }
        }

        return null;
    }

    private static bool IsShortGridTileCoord(string token)
    {
        if (!token.StartsWith("tile:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = token[5..];
        int comma = rest.IndexOf(',');
        return comma > 0 && !rest.Contains('@') && int.TryParse(rest[..comma], out _) && int.TryParse(rest[(comma + 1)..], out _);
    }

    private static (double X, double Y, double Z) PartyPosition(CampaignRunner runner)
    {
        if (ContinuousWorldDomain.IsActive(runner.State))
        {
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            return (pose.X, pose.Y, pose.Z);
        }

        return (runner.State.X + 0.5, runner.State.Y + 0.5, 0.0);
    }

    private static ResolvedEntity? FindCarriedItem(CampaignRunner runner, string token, bool allowDice = true)
    {
        // Shared party pack
        IReadOnlyList<ItemCopy?> shared = runner.State.Inventory.CopyCells;
        for (int c = 0; c < shared.Count; c++)
        {
            if (shared[c] is ItemCopy copy && ItemMatchesToken(copy, token))
            {
                return StimulusEngine.Resolve(runner, EntityPlace.StashItem(runner.State.Characters.Id, c), allowDice);
            }
        }

        // Member packs and worn equipment (top-level first, then nested inside carried containers).
        for (int m = 0; m < runner.State.Party.Count; m++)
        {
            Character member = runner.State.Party[m];
            IReadOnlyList<ItemCopy?> pack = member.Pack.CopyCells;
            for (int c = 0; c < pack.Count; c++)
            {
                if (pack[c] is ItemCopy copy && ItemMatchesToken(copy, token))
                {
                    return StimulusEngine.Resolve(runner, EntityPlace.PackItem(member.Id, c), allowDice);
                }
            }

            Dictionary<string, int> slotPos = new(StringComparer.Ordinal);
            for (int e = 0; e < member.Equipment.Count; e++)
            {
                ItemCopy copy = member.Equipment.CopyAt(e);
                string slot = StimulusEngine.SlotOfItem(runner.Rules, copy.Item);
                int pos = slotPos.GetValueOrDefault(slot);
                slotPos[slot] = pos + 1;
                if (ItemMatchesToken(copy, token))
                {
                    return StimulusEngine.Resolve(runner, EntityPlace.WornItem(member.Id, slot, pos), allowDice);
                }
            }
        }

        // Nested items inside shared inventory containers
        for (int c = 0; c < shared.Count; c++)
        {
            if (shared[c] is ItemCopy container
                && FindNestedInContainer(container, token, []) is List<int> path)
            {
                return StimulusEngine.Resolve(runner, EntityPlace.StashItem(runner.State.Characters.Id, c, path), allowDice);
            }
        }

        // Nested items inside member pack containers
        for (int m = 0; m < runner.State.Party.Count; m++)
        {
            IReadOnlyList<ItemCopy?> pack = runner.State.Party[m].Pack.CopyCells;
            for (int c = 0; c < pack.Count; c++)
            {
                if (pack[c] is ItemCopy container
                    && FindNestedInContainer(container, token, []) is List<int> path)
                {
                    return StimulusEngine.Resolve(runner, EntityPlace.PackItem(runner.State.Party[m].Id, c, path), allowDice);
                }
            }
        }

        return null;
    }

    private static List<int>? FindNestedInContainer(ItemCopy container, string token, List<int> prefix)
    {
        if (container.Contents is null || container.Contents.Count == 0)
        {
            return null;
        }

        for (int i = 0; i < container.Contents.Count; i++)
        {
            if (container.Contents[i] is not ItemCopy child)
            {
                continue;
            }

            List<int> childPath = [.. prefix, i];
            if (ItemMatchesToken(child, token))
            {
                return childPath;
            }

            if (FindNestedInContainer(child, token, childPath) is List<int> deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    private static bool ItemMatchesToken(ItemCopy copy, string token) =>
        string.Equals(copy.Item.Id, token, StringComparison.OrdinalIgnoreCase)
        || string.Equals(copy.Item.QualifiedId, token, StringComparison.OrdinalIgnoreCase)
        || string.Equals(copy.DisplayName, token, StringComparison.OrdinalIgnoreCase);

    private static void ConsumeItemAtPlace(CampaignRunner runner, EntityPlace place, ConditionClockIndex index)
    {
        index.Remove(place);
        if (ItemPlaceResolver.TryResolve(runner, place) is ResolvedItemPlace resolved)
        {
            resolved.Take();
        }
    }

    private static EntityPattern ParsePattern(RuleSet rules, Definition owner, JsonElement el)
    {
        string? id = el.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        string? kind = el.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() : null;
        HashSet<string> tags = SystemicDefinitions.ReadTags(el);
        string? condId = null;
        if (el.TryGetProperty("condition", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String)
        {
            condId = rules.Find(DefinitionTypes.Condition, cEl.GetString()!, out _, owner.Module)?.QualifiedId ?? cEl.GetString();
        }

        string? notCondId = null;
        if (el.TryGetProperty("not_condition", out JsonElement ncEl) && ncEl.ValueKind == JsonValueKind.String)
        {
            notCondId = rules.Find(DefinitionTypes.Condition, ncEl.GetString()!, out _, owner.Module)?.QualifiedId ?? ncEl.GetString();
        }

        Dictionary<string, string> state = new(StringComparer.Ordinal);
        if (el.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty kv in stEl.EnumerateObject())
            {
                state[kv.Name] = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString()! : kv.Value.GetRawText();
            }
        }

        double? reach = el.TryGetProperty("reach", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Number ? rEl.GetDouble() : null;
        bool facing = el.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.True;
        bool los = el.TryGetProperty("los", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.True;

        return new EntityPattern(id, kind, tags, condId, notCondId, state, reach, facing, los);
    }

    private static List<EntityPlace> ResolveOpRecipients(CampaignRunner runner, string to, ResolvedEntity? subject, ResolvedEntity target, bool allowDice = true) => to switch
    {
        "subject" => subject is not null ? [subject.Place] : [],
        "actor" or "self" => runner.State.Party.Count > 0 ? [EntityPlace.PartyMember(runner.State.Party[0].Id)] : [],
        "contents" => StimulusEngine.ResolveEmissionTargets(runner, target, "contents", allowDice: allowDice),
        "cell" => StimulusEngine.ResolveEmissionTargets(runner, target, "cell", allowDice: allowDice),
        "adjacent" => StimulusEngine.ResolveEmissionTargets(runner, target, "adjacent", allowDice: allowDice),
        _ => [target.Place],
    };

    private static ItemCopy ApplyItemState(ItemCopy copy, string key, JsonElement rawVal)
    {
        if (!copy.State.TryGetValue(key, out Value existing))
        {
            return copy;
        }

        if (TryCoerceScalar(existing.Type, rawVal, out Value next))
        {
            return copy.With(key, next);
        }

        return copy;
    }

    private static bool TryCoerceVariableValue(Definition variable, JsonElement rawVal, out Value value)
    {
        value = default;
        if (!variable.Json.TryGetProperty("value_type", out JsonElement vtEl)
            || vtEl.ValueKind != JsonValueKind.String
            || !ExprTypes.TryParse(vtEl.GetString()!, out ExprType expected))
        {
            return false;
        }

        return TryCoerceScalar(expected, rawVal, out value);
    }

    private static bool TryCoerceScalar(ExprType expected, JsonElement rawVal, out Value value)
    {
        value = default;
        switch (expected)
        {
            case ExprType.Boolean:
                if (rawVal.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    value = Value.Of(rawVal.GetBoolean());
                    return true;
                }

                if (rawVal.ValueKind == JsonValueKind.String && bool.TryParse(rawVal.GetString(), out bool b))
                {
                    value = Value.Of(b);
                    return true;
                }

                return false;

            case ExprType.Number:
                if (rawVal.ValueKind == JsonValueKind.Number && rawVal.TryGetDecimal(out decimal n))
                {
                    value = Value.Of(n);
                    return true;
                }

                if (rawVal.ValueKind == JsonValueKind.String
                    && decimal.TryParse(rawVal.GetString(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out decimal ns))
                {
                    value = Value.Of(ns);
                    return true;
                }

                return false;

            case ExprType.Text:
                value = Value.Of(rawVal.ValueKind == JsonValueKind.String ? rawVal.GetString()! : rawVal.GetRawText());
                return true;

            default:
                return false;
        }
    }

    private static bool CheckSpatialConstraints(CampaignRunner runner, EntityPattern pattern, ResolvedEntity target, out string reason)
    {
        reason = "";
        if (pattern.Reach is null && !pattern.Facing && !pattern.Los)
        {
            return true;
        }

        if (target.AreaId is null
            || !string.Equals(target.AreaId, runner.State.Area.QualifiedId, StringComparison.Ordinal))
        {
            reason = $"{target.Name} is not here.";
            return false;
        }

        if (ContinuousAreaConfig.IsContinuous(runner.State.Area)
            && ContinuousWorldDomain.Find(runner.State.Domains) is ContinuousPoseState pose)
        {
            Definition area = runner.State.Area;
            ContinuousAreaConfig config = ContinuousAreaConfig.Read(area);
            SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);
            CampaignContext ctx = new(runner, new DiceRoller(Kernel.Random.DeterministicRandom.Shared, runner.State.Seed, "target.spatial"), []);
            WorldTarget wt = runner.Rules.Domains.ResolveTarget(ctx, target.Place.Key)
                ?? CoreTargetHelpers.WrapResolved(target);
            if (wt.Position is null)
            {
                reason = $"{target.Name} is not here.";
                return false;
            }

            double dist3d = ContinuousSpatialTargeting.DistanceToTarget(eye, wt);
            if (pattern.Reach is double contReach && dist3d > contReach + 1e-6)
            {
                reason = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{target.Name} is too far away (distance {dist3d:F2}u, reach {contReach:0.##}).");
                return false;
            }

            if (pattern.Facing && dist3d > 0.15)
            {
                ContinuousSpatialTargeting.TargetBounds bounds = ContinuousSpatialTargeting.BoundsOf(wt);
                double fdx = bounds.Center.X - eye.X;
                double fdy = bounds.Center.Y - eye.Y;
                double hDist = Math.Sqrt((fdx * fdx) + (fdy * fdy));
                if (hDist > 1e-4)
                {
                    double targetYaw = Math.Atan2(fdx, -fdy) * (180.0 / Math.PI);
                    double delta = (targetYaw - pose.Yaw) % 360.0;
                    if (delta > 180.0) delta -= 360.0;
                    if (delta < -180.0) delta += 360.0;
                    if (Math.Abs(delta) > 65.0)
                    {
                        reason = $"Turn to face toward {target.Name} first.";
                        return false;
                    }
                }
            }

            if (pattern.Los && !ContinuousSpatialTargeting.HasSight(runner, area, eye, wt))
            {
                reason = $"Your view of {target.Name} is blocked.";
                return false;
            }

            return true;
        }

        if (target.X is not int tx || target.Y is not int ty)
        {
            reason = $"{target.Name} is not here.";
            return false;
        }

        int px = runner.State.X;
        int py = runner.State.Y;
        int dx = tx - px;
        int dy = ty - py;
        int dist = Math.Abs(dx) + Math.Abs(dy);

        if (pattern.Reach is double reach && dist > reach + 1e-6)
        {
            reason = $"{target.Name} is too far away (distance {dist}, reach {reach:0.##}).";
            return false;
        }

        if (pattern.Facing && dist > 0)
        {
            (int fx, int fy) = Facings.Step(runner.State.Facing);
            int forward = dx * fx + dy * fy;
            int lateral = Math.Abs(dx * fy - dy * fx);
            if (forward <= 0 || forward < lateral)
            {
                string dirName = Math.Abs(dx) >= Math.Abs(dy)
                    ? (dx > 0 ? "east" : "west")
                    : (dy > 0 ? "south" : "north");
                reason = $"Turn to face {dirName} toward {target.Name} first.";
                return false;
            }
        }

        if (pattern.Los && dist > 0 && !HasLineOfSight(runner, runner.State.Area, px, py, tx, ty))
        {
            reason = $"Your view of {target.Name} is blocked.";
            return false;
        }

        return true;
    }

    private static bool HasLineOfSight(CampaignRunner runner, Definition area, int x0, int y0, int x1, int y1)
    {
        AreaMap map = AutoTiler.MapOf(runner.Rules, area);
        runner.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);

        int dx = Math.Abs(x1 - x0);
        int dy = Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : -1;
        int sy = y0 < y1 ? 1 : -1;
        int err = dx - dy;
        int cx = x0;
        int cy = y0;

        while (cx != x1 || cy != y1)
        {
            int e2 = err * 2;
            int nx = cx;
            int ny = cy;
            if (e2 > -dy)
            {
                err -= dy;
                nx += sx;
            }

            if (e2 < dx)
            {
                err += dx;
                ny += sy;
            }

            if (nx != cx && ny != cy)
            {
                Facing hDir = nx > cx ? Facing.East : Facing.West;
                Facing vDir = ny > cy ? Facing.South : Facing.North;
                bool elbowA = AreaMap.EffectiveEdge(runner.Grid.EdgeFor(area, map, cx, cy, hDir), hDir) == Edge.Open
                    && !runner.Lighting.DoesCellBlockSight(area, tilemap, nx, cy)
                    && AreaMap.EffectiveEdge(runner.Grid.EdgeFor(area, map, nx, cy, vDir), vDir) == Edge.Open;
                bool elbowB = AreaMap.EffectiveEdge(runner.Grid.EdgeFor(area, map, cx, cy, vDir), vDir) == Edge.Open
                    && !runner.Lighting.DoesCellBlockSight(area, tilemap, cx, ny)
                    && AreaMap.EffectiveEdge(runner.Grid.EdgeFor(area, map, cx, ny, hDir), hDir) == Edge.Open;
                if (!elbowA && !elbowB)
                {
                    return false;
                }
            }
            else
            {
                Facing stepDir = nx > cx ? Facing.East
                    : nx < cx ? Facing.West
                    : ny > cy ? Facing.South
                    : Facing.North;
                if (AreaMap.EffectiveEdge(runner.Grid.EdgeFor(area, map, cx, cy, stepDir), stepDir) != Edge.Open)
                {
                    return false;
                }
            }

            if ((nx != x1 || ny != y1) && runner.Lighting.DoesCellBlockSight(area, tilemap, nx, ny))
            {
                return false;
            }

            cx = nx;
            cy = ny;
        }

        return true;
    }

    private static bool MatchesVerb(CompiledInteractionRule rule, string verb) =>
        rule.Verbs.Any(v => string.Equals(v, verb, StringComparison.OrdinalIgnoreCase))
        || rule.Aliases.Any(a => string.Equals(a, verb, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesPattern(RuleSet rules, EntityPattern pattern, ResolvedEntity entity)
    {
        if (pattern.Kind is not null && !string.Equals(pattern.Kind, entity.Kind, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (pattern.Id is not null
            && !string.Equals(pattern.Id, entity.LocalId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(pattern.Id, entity.DefinitionId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string tag in pattern.Tags)
        {
            if (!entity.Tags.Contains(tag))
            {
                return false;
            }
        }

        if (pattern.ConditionId is not null && !entity.Conditions.Entries.Any(e => e.Condition.QualifiedId == pattern.ConditionId || e.Condition.Id == pattern.ConditionId))
        {
            return false;
        }

        if (pattern.NotConditionId is not null && entity.Conditions.Entries.Any(e => e.Condition.QualifiedId == pattern.NotConditionId || e.Condition.Id == pattern.NotConditionId))
        {
            return false;
        }

        foreach ((string key, string expected) in pattern.State)
        {
            string? actual = null;
            if (entity.ItemCopy is ItemCopy ic && ic.State.TryGetValue(key, out Value iv))
            {
                actual = iv.ToString();
            }
            else if (entity.ObjectState is WorldObjectState os && os.Values.TryGetValue(key, out string? ov))
            {
                actual = ov;
            }

            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesStaticSummary(
        EntityPattern pattern,
        string idOrKind,
        string? resolvedId,
        string? knownKind,
        IReadOnlySet<string> tags,
        IReadOnlySet<string>? conditions,
        out string reason)
    {
        if (pattern.Kind is not null && knownKind is not null && !string.Equals(pattern.Kind, knownKind, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"kind '{knownKind}' != '{pattern.Kind}'";
            return false;
        }

        static bool IdsMatch(string patternId, string candidateId) =>
            string.Equals(patternId, candidateId, StringComparison.OrdinalIgnoreCase)
            || candidateId.EndsWith(":" + patternId, StringComparison.OrdinalIgnoreCase)
            || candidateId.EndsWith("@" + patternId, StringComparison.OrdinalIgnoreCase)
            || patternId.EndsWith(":" + candidateId, StringComparison.OrdinalIgnoreCase)
            || patternId.EndsWith("@" + candidateId, StringComparison.OrdinalIgnoreCase);

        if (pattern.Id is not null
            && !IdsMatch(pattern.Id, idOrKind)
            && (resolvedId is null || !IdsMatch(pattern.Id, resolvedId)))
        {
            reason = $"id '{idOrKind}' != '{pattern.Id}'";
            return false;
        }

        foreach (string tag in pattern.Tags)
        {
            if (!tags.Contains(tag))
            {
                reason = $"missing tag '{tag}'";
                return false;
            }
        }

        if (pattern.ConditionId is not null && conditions is not null && !conditions.Contains(pattern.ConditionId))
        {
            reason = $"missing condition '{pattern.ConditionId}'";
            return false;
        }

        if (pattern.NotConditionId is not null && conditions is not null && conditions.Contains(pattern.NotConditionId))
        {
            reason = $"blocked by condition '{pattern.NotConditionId}'";
            return false;
        }

        reason = "ok";
        return true;
    }

    private static bool EvaluateWhen(CampaignRunner runner, Definition owner, DiceRoller dice, Definition? scopeArea = null)
    {
        return runner.IsTrue(owner, "$.when", scopeArea);
    }

    private static List<(string Kind, string Id, string QualifiedId, HashSet<string> Tags)> CollectLoadedEntities(RuleSet rules)
    {
        List<(string Kind, string Id, string QualifiedId, HashSet<string> Tags)> entities = [];
        foreach (Definition item in rules.OfType(DefinitionTypes.Item))
        {
            entities.Add(("item", item.Id, item.QualifiedId, SystemicDefinitions.ReadTags(item.Json)));
        }

        foreach (Definition template in rules.OfType(DefinitionTypes.Character))
        {
            entities.Add(("party", template.Id, template.QualifiedId, SystemicDefinitions.ReadTags(template.Json)));
        }

        foreach (Definition tileset in rules.OfType(DefinitionTypes.Tileset))
        {
            if (tileset.Json.TryGetProperty("tiles", out JsonElement tiles) && tiles.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty tile in tiles.EnumerateObject())
                {
                    entities.Add(("tile", tile.Name, $"{tileset.QualifiedId}:{tile.Name}", SystemicDefinitions.ReadTags(tile.Value)));
                }
            }
        }

        foreach (Definition area in rules.OfType(DefinitionTypes.Area))
        {
            if (area.Json.TryGetProperty("objects", out JsonElement objs) && objs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement obj in objs.EnumerateArray())
                {
                    string oid = obj.GetProperty("id").GetString()!;
                    entities.Add(("object", oid, $"{area.QualifiedId}@{oid}", SystemicDefinitions.ReadTags(obj)));
                }
            }

            if (area.Json.TryGetProperty("interactables", out JsonElement ints) && ints.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement inter in ints.EnumerateArray())
                {
                    string iid = inter.GetProperty("id").GetString()!;
                    entities.Add(("object", iid, $"{area.QualifiedId}@{iid}", SystemicDefinitions.ReadTags(inter)));
                }
            }

            if (area.Json.TryGetProperty("actors", out JsonElement actors) && actors.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement actor in actors.EnumerateArray())
                {
                    string aid = actor.GetProperty("id").GetString()!;
                    entities.Add(("actor", aid, $"{area.QualifiedId}@{aid}", SystemicDefinitions.ReadTags(actor)));
                }
            }
        }

        return entities;
    }

    private static bool RulesCanOverlap(
        CompiledInteractionRule a,
        CompiledInteractionRule b,
        List<(string Kind, string Id, string QualifiedId, HashSet<string> Tags)> loadedEntities)
    {
        HashSet<string> verbsA = new(a.Verbs.Concat(a.Aliases), StringComparer.OrdinalIgnoreCase);
        if (!b.Verbs.Concat(b.Aliases).Any(verbsA.Contains))
        {
            return false;
        }

        if ((a.Subject is null) != (b.Subject is null))
        {
            return false;
        }

        if (a.Subject is not null && !PatternsCanOverlap(a.Subject, b.Subject!, loadedEntities))
        {
            return false;
        }

        return PatternsCanOverlap(a.Target, b.Target, loadedEntities);
    }

    private static bool PatternsCanOverlap(
        EntityPattern a,
        EntityPattern b,
        List<(string Kind, string Id, string QualifiedId, HashSet<string> Tags)> loadedEntities)
    {
        if (a.Kind is not null && b.Kind is not null && !string.Equals(a.Kind, b.Kind, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (a.Id is not null && b.Id is not null && !string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (a.ConditionId is not null && b.NotConditionId is not null && string.Equals(a.ConditionId, b.NotConditionId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (b.ConditionId is not null && a.NotConditionId is not null && string.Equals(b.ConditionId, a.NotConditionId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach ((string k, string va) in a.State)
        {
            if (b.State.TryGetValue(k, out string? vb) && !string.Equals(va, vb, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // If one tag set is a subset of the other (including either being empty), the patterns structurally overlap.
        if (a.Tags.Count == 0 || b.Tags.Count == 0
            || a.Tags.All(b.Tags.Contains)
            || b.Tags.All(a.Tags.Contains))
        {
            return true;
        }

        // Incomparable tag sets (e.g. `igniter` vs `water_source`): overlap only if a loaded entity carries both tag sets.
        string? requiredKind = a.Kind ?? b.Kind;
        string? requiredId = a.Id ?? b.Id;
        foreach ((string kind, string id, string qid, HashSet<string> tags) in loadedEntities)
        {
            if (requiredKind is not null && !string.Equals(requiredKind, kind, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (requiredId is not null
                && !string.Equals(requiredId, id, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(requiredId, qid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (a.Tags.All(tags.Contains) && b.Tags.All(tags.Contains))
            {
                return true;
            }
        }

        return false;
    }

    private static string SpecificityHint(CompiledInteractionRule a, CompiledInteractionRule b)
    {
        int scoreA = PatternNarrowScore(a.Subject) + PatternNarrowScore(a.Target);
        int scoreB = PatternNarrowScore(b.Subject) + PatternNarrowScore(b.Target);
        if (scoreB > scoreA)
        {
            return $"Hint: '{b.Id}' is narrower than '{a.Id}', so adding \"overrides\": [\"{a.Id}\"] on '{b.Id}' is likely intended.";
        }

        if (scoreA > scoreB)
        {
            return $"Hint: '{a.Id}' is narrower than '{b.Id}', so adding \"overrides\": [\"{b.Id}\"] on '{a.Id}' is likely intended.";
        }

        return $"Add \"overrides\": [\"{a.Id}\"] on '{b.Id}' (or vice versa) to state which rule wins.";
    }

    private static int PatternNarrowScore(EntityPattern? p) =>
        p is null ? 0 : (p.Id is not null ? 10 : 0) + (p.Kind is not null ? 2 : 0) + p.Tags.Count + (p.ConditionId is not null ? 1 : 0) + p.State.Count;

    private static void CheckCoOccurringMaterials(
        RuleSet rules,
        List<Definition> materials,
        Dictionary<string, HashSet<string>> materialOverrides,
        Action<Definition, string, string, string> error)
    {
        if (materials.Count < 2)
        {
            return;
        }

        // Gather every static tag set on loaded items, characters, area objects, interactables, and tileset tiles.
        List<(Definition Owner, string Label, HashSet<string> Tags)> tagSets = [];
        foreach (Definition def in rules.Definitions)
        {
            if (def.Type == DefinitionTypes.Item || def.Type == DefinitionTypes.Character)
            {
                HashSet<string> tags = SystemicDefinitions.ReadTags(def.Json);
                if (tags.Count >= 2)
                {
                    tagSets.Add((def, def.QualifiedId, tags));
                }
            }
            else if (def.Type == DefinitionTypes.Area)
            {
                if (def.Json.TryGetProperty("objects", out JsonElement objs) && objs.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement obj in objs.EnumerateArray())
                    {
                        HashSet<string> tags = SystemicDefinitions.ReadTags(obj);
                        if (tags.Count >= 2)
                        {
                            tagSets.Add((def, $"{def.QualifiedId}@{obj.GetProperty("id").GetString()}", tags));
                        }
                    }
                }
            }
            else if (def.Type == DefinitionTypes.Tileset && def.Json.TryGetProperty("tiles", out JsonElement tiles) && tiles.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty kv in tiles.EnumerateObject())
                {
                    HashSet<string> tags = SystemicDefinitions.ReadTags(kv.Value);
                    if (tags.Count >= 2)
                    {
                        tagSets.Add((def, $"{def.QualifiedId}:tile[{kv.Name}]", tags));
                    }
                }
            }
        }

        foreach ((Definition owner, string label, HashSet<string> tags) in tagSets)
        {
            List<Definition> matching = materials.Where(m => tags.Contains(m.Json.GetProperty("tag").GetString()!)).ToList();
            if (matching.Count < 2)
            {
                continue;
            }

            for (int i = 0; i < matching.Count; i++)
            {
                for (int j = i + 1; j < matching.Count; j++)
                {
                    Definition a = matching[i];
                    Definition b = matching[j];
                    if (OverridesTransitively(materialOverrides, a.QualifiedId, b.QualifiedId)
                        || OverridesTransitively(materialOverrides, b.QualifiedId, a.QualifiedId))
                    {
                        continue;
                    }

                    // Check if they collide on the same (bucket, stimulus).
                    HashSet<(string Bucket, string Stim)> aPairs = SystemicDefinitions.CatchesOf(a)
                        .Select(c => (StimulusEngine.CatchBucketKey(rules, a, c), rules.Find(SystemicDefinitions.Stimulus, c.StimulusRef, out _, a.Module)?.QualifiedId ?? c.StimulusRef))
                        .ToHashSet();
                    foreach (MaterialCatchSpec bc in SystemicDefinitions.CatchesOf(b))
                    {
                        (string Bucket, string Stim) pair = (StimulusEngine.CatchBucketKey(rules, b, bc), rules.Find(SystemicDefinitions.Stimulus, bc.StimulusRef, out _, b.Module)?.QualifiedId ?? bc.StimulusRef);
                        if (aPairs.Contains(pair))
                        {
                            error(owner, "material.overlap", "$",
                                $"Entity '{label}' carries co-occurring material tags for '{a.QualifiedId}' and '{b.QualifiedId}', both reacting to stimulus '{pair.Stim}' in '{pair.Bucket}' without declared \"overrides\".");
                            break;
                        }
                    }
                }
            }
        }
    }

    private static Dictionary<string, HashSet<string>> BuildOverrideGraph(
        RuleSet rules,
        List<CompiledInteractionRule> compiled,
        Dictionary<string, CompiledInteractionRule> byId)
    {
        Dictionary<string, HashSet<string>> graph = new(StringComparer.Ordinal);
        foreach (CompiledInteractionRule rule in compiled)
        {
            HashSet<string> edges = new(StringComparer.Ordinal);
            foreach (string ovRef in rule.Overrides)
            {
                if (ResolveOverrideId(rules, rule.Owner, ovRef, byId) is string resolved)
                {
                    edges.Add(resolved);
                }
            }

            graph[rule.Id] = edges;
        }

        return graph;
    }

    private static string? ResolveOverrideId(RuleSet rules, Definition owner, string rawRef, Dictionary<string, CompiledInteractionRule> byId)
    {
        if (byId.ContainsKey(rawRef))
        {
            return rawRef;
        }

        if (rules.Find(SystemicDefinitions.Interaction, rawRef, out _, owner.Module) is Definition def && byId.ContainsKey(def.QualifiedId))
        {
            return def.QualifiedId;
        }

        return null;
    }

    private static bool OverridesTransitively(Dictionary<string, HashSet<string>> graph, string from, string target)
    {
        if (!graph.TryGetValue(from, out HashSet<string>? direct) || direct.Count == 0)
        {
            return false;
        }

        HashSet<string> visited = new(StringComparer.Ordinal) { from };
        Queue<string> queue = new(direct);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (cur == target)
            {
                return true;
            }

            if (visited.Add(cur) && graph.TryGetValue(cur, out HashSet<string>? next))
            {
                foreach (string n in next)
                {
                    queue.Enqueue(n);
                }
            }
        }

        return false;
    }

    private static void CheckOverrideCycles(
        Dictionary<string, Definition> owners,
        Dictionary<string, HashSet<string>> graph,
        string code,
        Action<Definition, string, string, string> error)
    {
        foreach ((string id, Definition owner) in owners)
        {
            if (OverridesTransitively(graph, id, id))
            {
                error(owner, code, "$.overrides", $"Override cycle detected involving '{id}'. Override graphs must be acyclic.");
            }
        }
    }

    private static bool ReferencesCreatureOnlySelf(string exprText)
    {
        int idx = 0;
        while ((idx = exprText.IndexOf("self.", idx, StringComparison.Ordinal)) >= 0)
        {
            int after = idx + 5;
            if (!exprText.AsSpan(after).StartsWith("tag.", StringComparison.Ordinal))
            {
                return true;
            }

            idx = after;
        }

        return false;
    }
}

/// <summary>Typed context passed to a TypeScript interaction handler registered via <c>tales.interactions.handle</c>.</summary>
public sealed class InteractionHandlerContext(
    CampaignRunner runner,
    string verb,
    ResolvedEntity? subject,
    ResolvedEntity target,
    long nowMs,
    DiceRoller dice,
    ConditionClockIndex index,
    List<PlayFact> facts)
{
    public CampaignRunner Runner => runner;

    public string Verb => verb;

    public ResolvedEntity? Subject => subject;

    public ResolvedEntity Target => target;

    public long NowMs => nowMs;

    public DiceRoller Dice => dice;

    public ConditionClockIndex Index => index;

    public List<PlayFact> Facts => facts;
}
