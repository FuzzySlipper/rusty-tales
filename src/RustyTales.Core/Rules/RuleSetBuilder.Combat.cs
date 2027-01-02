using System.Text.Json;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    /// <summary>A field's terrain keys are single characters with a cost of 1 or more; an encounter's rows fit every field and use its keys.</summary>
    private void CheckTerrain()
    {
        List<Definition> fielded = _rules.OfType(DefinitionTypes.Combat).Where(combat => combat.Json.TryGetProperty("field", out _)).ToList();
        foreach (Definition combat in fielded)
        {
            JsonElement field = combat.Json.GetProperty("field");
            if (field.TryGetProperty("figure_scale", out JsonElement figureScaleEl))
            {
                double scale = figureScaleEl.GetDouble();
                if (!double.IsFinite(scale) || scale <= 0.0)
                {
                    Error(combat, "combat.field", "$.field.figure_scale", "combat.field.figure_scale must be greater than 0.");
                }
            }

            if (!field.TryGetProperty("terrain", out JsonElement terrain))
            {
                continue;
            }

            foreach (JsonProperty entry in terrain.EnumerateObject())
            {
                if (entry.Name.Length != 1 || entry.Name[0] == CombatField.Open || char.IsWhiteSpace(entry.Name[0]))
                {
                    Error(combat, "combat.terrain", $"$.field.terrain.{entry.Name}", $"Terrain keys are one character other than '{CombatField.Open}' (open ground) and spaces, but '{entry.Name}' isn't.");
                }

                if (entry.Value.TryGetProperty("cost", out JsonElement cost) && cost.GetInt32() < 1)
                {
                    Error(combat, "combat.terrain", $"$.field.terrain.{entry.Name}.cost", "A terrain's cost must be at least 1.");
                }
            }
        }

        foreach (Definition encounter in _rules.OfType(DefinitionTypes.Encounter))
        {
            if (encounter.Json.TryGetProperty("members", out JsonElement entries))
            {
                for (int i = 0; i < entries.GetArrayLength(); i++)
                {
                    JsonElement entry = entries[i];
                    if (entry.TryGetProperty("group", out JsonElement groupEl) && groupEl.GetInt32() < 0)
                    {
                        Error(encounter, "encounter.group", $"$.members[{i}].group", "Encounter member group must be 0 or greater.");
                    }

                    if (entry.TryGetProperty("chance", out JsonElement chanceEl))
                    {
                        double chance = chanceEl.GetDouble();
                        if (chance < 0 || chance > 1)
                        {
                            Error(encounter, "encounter.chance", $"$.members[{i}].chance", "Encounter member chance must be between 0 and 1.");
                        }
                    }

                    if (entry.TryGetProperty("row", out JsonElement rowEl) && rowEl.GetInt32() < 1)
                    {
                        Error(encounter, "encounter.row", $"$.members[{i}].row", "An encounter group's row is a line on its side's board, 1 the leading line; it must be at least 1.");
                    }
                }
            }

            if (!encounter.Json.TryGetProperty("terrain", out JsonElement rows))
            {
                continue;
            }

            if (fielded.Count == 0)
            {
                Error(encounter, "encounter.terrain", "$.terrain", "Terrain needs a combat field to lie on, but no combat definition has a \"field\".");
                continue;
            }

            List<string> lines = rows.EnumerateArray().Select(row => row.GetString()!).ToList();
            List<Definition> applicableCombats = fielded
                .Where(c => !string.Equals(c.Module, encounter.Module, StringComparison.Ordinal)
                    && ((c.Json.TryGetProperty("layout", out JsonElement layEl) && layEl.GetString() == Grids.AreaCombatProjector.InPlaceLayout)
                        || (c.Json.TryGetProperty("presentation", out JsonElement presEl) && presEl.GetString() == Grids.AreaCombatProjector.InPlaceLayout))
                    ? false
                    : true)
                .ToList();
            if (applicableCombats.Count == 0)
            {
                applicableCombats = fielded;
            }

            foreach (Definition combat in applicableCombats)
            {
                JsonElement field = combat.Json.GetProperty("field");
                int width = field.GetProperty("width").GetInt32();
                int height = field.GetProperty("height").GetInt32();
                if (lines.Count != height || lines.Any(line => line.Length != width))
                {
                    Error(encounter, "encounter.terrain", "$.terrain", $"Combat '{combat.Id}' has a {width} by {height} field, so terrain needs {height} rows of {width} characters, but it has {lines.Count} rows of {string.Join(", ", lines.Select(line => line.Length).Distinct())}.");
                    continue;
                }

                Dictionary<char, Terrain> kinds = CombatField.Kinds(field);
                for (int y = 0; y < lines.Count; y++)
                {
                    foreach (char key in lines[y].Where(key => key != CombatField.Open && !kinds.ContainsKey(key)).Distinct())
                    {
                        string known = kinds.Count == 0 ? "It declares no terrain." : $"Its terrain: {string.Join(", ", kinds.Keys.Select(k => $"'{k}'"))}.";
                        Error(encounter, "encounter.terrain", $"$.terrain[{y}]", $"'{key}' is not open ground ('{CombatField.Open}') or terrain the field of combat '{combat.Id}' declares. {known}");
                    }
                }
            }
        }
    }

    private void CheckActions()
    {
        CheckTerrain();
        foreach (Definition combat in _rules.OfType(DefinitionTypes.Combat))
        {
            if (combat.Json.TryGetProperty("round_limit", out JsonElement limit) && limit.GetInt32() < 1)
            {
                Error(combat, "combat.round-limit", "$.round_limit", "round_limit must be at least 1.");
            }

            if (combat.Json.TryGetProperty("board_width", out JsonElement boardWidth) && boardWidth.GetInt32() < 1)
            {
                Error(combat, "combat.board-width", "$.board_width", "board_width is how many stand to a line on a side's board; it must be at least 1.");
            }

            bool elective = combat.Json.TryGetProperty("initiative_mode", out JsonElement mode) && mode.GetString() == "elective";
            bool actionSlots = combat.Json.TryGetProperty("schedule", out JsonElement scheduleEl)
                && scheduleEl.ValueKind == JsonValueKind.Object
                && scheduleEl.TryGetProperty("mode", out JsonElement schedModeEl)
                && schedModeEl.GetString() == "action_slots";
            if (combat.Json.TryGetProperty("schedule", out JsonElement schedCheck) && schedCheck.ValueKind == JsonValueKind.Object)
            {
                if (schedCheck.TryGetProperty("ticks_per_round", out JsonElement ticksEl) && ticksEl.GetInt32() < 1)
                {
                    Error(combat, "combat.schedule", "$.schedule.ticks_per_round", "schedule.ticks_per_round must be at least 1.");
                }

                if (schedCheck.TryGetProperty("max_slots", out JsonElement maxSlotsEl) && maxSlotsEl.GetInt32() < 1)
                {
                    Error(combat, "combat.schedule", "$.schedule.max_slots", "schedule.max_slots must be at least 1.");
                }
            }

            bool simultaneous = combat.Json.TryGetProperty("turns", out JsonElement turns) && turns.GetString() == "simultaneous";
            if (simultaneous && (elective || actionSlots))
            {
                Error(combat, "combat.turns", "$.turns", $"In simultaneous turns nobody goes first, so they can't be combined with {(elective ? "initiative_mode \"elective\"" : "schedule.mode \"action_slots\"")}. Remove one of the two.");
            }

            bool hasAnyRolledInitiativeField = combat.Json.TryGetProperty("initiative", out _)
                || combat.Json.TryGetProperty("initiative_by", out _)
                || combat.Json.TryGetProperty("initiative_order", out _)
                || combat.Json.TryGetProperty("initiative_each", out _);
            if ((!elective && !actionSlots && !simultaneous) || (actionSlots && hasAnyRolledInitiativeField))
            {
                foreach (string field in new[] { "initiative", "initiative_by", "initiative_order", "initiative_each" })
                {
                    if (!combat.Json.TryGetProperty(field, out _))
                    {
                        Error(combat, "combat.initiative", $"$.{field}", actionSlots
                            ? $"When action_slots specifies rolled initiative fallback fields, \"{field}\" is also required (or omit all four rolled initiative fields to use deterministic listing order)."
                            : $"Rolled initiative needs \"{field}\"; use initiative_mode \"elective\" or schedule.mode \"action_slots\" when another schedule drives turn order.");
                    }
                }
            }

            if (combat.Json.TryGetProperty("hit_locations", out JsonElement hitLocations))
            {
                JsonElement locs = hitLocations.GetProperty("locations");
                if (locs.GetArrayLength() == 0)
                {
                    Error(combat, "combat.hit-locations", "$.hit_locations.locations", "hit_locations.locations needs at least one hit location.");
                }

                HashSet<string> locIds = new(StringComparer.Ordinal);
                int locIndex = 0;
                foreach (JsonElement loc in locs.EnumerateArray())
                {
                    string locId = loc.GetProperty("id").GetString()!;
                    if (!DefinitionIds.IsValid(locId) || locId is "all" or "default")
                    {
                        Error(combat, "combat.hit-locations", $"$.hit_locations.locations[{locIndex}].id", $"'{locId}' is not a valid hit location ID (use {DefinitionIds.FormatDescription}, other than \"all\" or \"default\").");
                    }
                    else if (!locIds.Add(locId))
                    {
                        Error(combat, "combat.hit-locations", $"$.hit_locations.locations[{locIndex}].id", $"Duplicate hit location ID '{locId}'.");
                    }

                    locIndex++;
                }
            }
        }

        HashSet<string> budget = _rules.OfType(DefinitionTypes.Combat)
            .SelectMany(combat => combat.Json.GetProperty("budget").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()!))
            .ToHashSet();
        foreach (Definition check in _rules.OfType(DefinitionTypes.Check))
        {
            if (!check.Json.TryGetProperty("post_roll", out JsonElement options))
            {
                continue;
            }

            for (int index = 0; index < options.GetArrayLength(); index++)
            {
                JsonElement option = options[index];
                bool bonus = option.TryGetProperty("bonus", out _);
                bool reroll = option.TryGetProperty("reroll", out JsonElement rerollValue) && rerollValue.GetBoolean();
                if (bonus == reroll)
                {
                    Error(check, "check.post-roll", $"$.post_roll[{index}]", "A post-roll option needs exactly one effect: a \"bonus\" expression or \"reroll\": true.");
                }

                if (_rules.References.TryGetValue((check, $"$.post_roll[{index}].track"), out Definition? track)
                    && track.Type != DefinitionTypes.Track)
                {
                    Error(check, "check.post-roll", $"$.post_roll[{index}].track", $"'{track.QualifiedId}' is not a resource track.");
                }
            }
        }

        foreach (Definition reaction in _rules.OfType(DefinitionTypes.Reaction))
        {
            foreach (JsonProperty entry in reaction.Json.GetProperty("cost").EnumerateObject().Where(entry => !budget.Contains(entry.Name)))
            {
                string known = budget.Count == 0 ? "No combat definition declares a budget." : $"Budget IDs: {string.Join(", ", budget.Order(StringComparer.Ordinal))}.";
                Error(reaction, "action.cost", $"$.cost.{entry.Name}", $"'{entry.Name}' is not a budget in any combat definition. {known}");
            }
        }

        foreach (Definition action in _rules.OfType(DefinitionTypes.Action))
        {
            JsonElement cost = action.Json.GetProperty("cost");
            foreach (JsonProperty entry in cost.EnumerateObject())
            {
                if (!budget.Contains(entry.Name))
                {
                    string known = budget.Count == 0 ? "No combat definition declares a budget." : $"Budget IDs: {string.Join(", ", budget.Order(StringComparer.Ordinal))}.";
                    Error(action, "action.cost", $"$.cost.{entry.Name}", $"'{entry.Name}' is not a budget in any combat definition. {known}");
                }
                else if (entry.Value.GetInt32() < 0)
                {
                    Error(action, "action.cost", $"$.cost.{entry.Name}", "Costs can't be negative.");
                }
            }

            if (!cost.EnumerateObject().Any(entry => entry.Value.GetInt32() > 0)
                && !(action.Json.TryGetProperty("available", out _)
                    && ContainsOperation(action.Json, "grant_budget"))
                && !IsReactionAction(action))
            {
                Error(action, "action.cost", "$.cost", "An action must cost at least 1 of some budget, or a creature could take it forever.");
            }

            if (action.Json.TryGetProperty("portions", out _) && action.Json.GetProperty("target").GetString() is "self" or "all_enemies" or "all_allies")
            {
                Error(action, "action.portions", "$.portions", "Portions go to one target at a time; a self or whole-side action can't divide its effect. Use a target of enemy, ally, hurt_ally or fallen_ally.");
            }

            if (action.Json.TryGetProperty("swings", out _))
            {
                if (action.Json.TryGetProperty("portions", out _))
                {
                    Error(action, "action.swings", "$.swings", "An action cannot declare both \"swings\" and \"portions\"; use \"swings\" for repeated strikes on one target or \"portions\" to distribute across targets.");
                }

                if (action.Json.GetProperty("target").GetString() is "all_enemies" or "all_allies" or "enemy_group" or "ally_group")
                {
                    Error(action, "action.swings", "$.swings", "Swings strike one chosen target repeatedly; use a single-target kind (enemy, ally, hurt_ally, fallen_ally or self).");
                }
            }

            bool hasCheck = action.Json.TryGetProperty("check", out _);
            if (action.Json.TryGetProperty("outcomes", out JsonElement outcomes))
            {
                if (!hasCheck)
                {
                    Error(action, "action.outcomes", "$.outcomes", "Outcomes need a check to choose between them. Add \"check\", or put the operations in \"always\".");
                }
                else if (_rules.References.TryGetValue((action, "$.check"), out Definition? check))
                {
                    CheckOutcomes(action, check, outcomes, "$.outcomes");
                }
            }

            if (!hasCheck && action.Json.TryGetProperty("check_bonus", out _))
            {
                Error(action, "action.check-bonus", "$.check_bonus", "check_bonus adds to the action's check, but it has none. Add \"check\", or give the bonus to a check operation's \"bonus\".");
            }

            if (!hasCheck && action.Json.TryGetProperty("check_target_bonus", out _))
            {
                Error(action, "action.check-bonus", "$.check_target_bonus", "check_target_bonus adjusts the action's check target, but it has none. Add \"check\".");
            }

            if (action.Json.TryGetProperty("hit_location", out JsonElement hitLocation))
            {
                if (hitLocation.TryGetProperty("check", out _))
                {
                    if (hitLocation.TryGetProperty("outcomes", out JsonElement locCheckOutcomes)
                        && _rules.References.TryGetValue((action, "$.hit_location.check"), out Definition? locCheck))
                    {
                        CheckOutcomes(action, locCheck, locCheckOutcomes, "$.hit_location.outcomes");
                    }
                }
                else if (hitLocation.TryGetProperty("outcomes", out _))
                {
                    Error(action, "action.hit-location", "$.hit_location.outcomes", "hit_location.outcomes needs hit_location.check; use location_outcomes to branch directly by location.");
                }
            }

            if (!hasCheck && !action.Json.TryGetProperty("always", out _) && !action.Json.TryGetProperty("location_outcomes", out _) && !action.Json.TryGetProperty("hit_location", out _))
            {
                Error(action, "action.outcomes", "$", "An action needs \"always\" operations, or a \"check\" with \"outcomes\"; otherwise it does nothing.");
            }

            if (action.Json.TryGetProperty("cast", out JsonElement castEl) && castEl.GetBoolean() && action.Json.GetProperty("target").GetString() != "enemy")
            {
                Error(action, "action.cast", "$.cast", "A blow cast through the boards aims at one enemy; give it target \"enemy\", or drop cast.");
            }

            if (action.Json.TryGetProperty("target_budget", out _) && action.Json.TryGetProperty("portions", out _))
            {
                Error(action, "action.target-budget", "$.target_budget", "An action cannot declare both \"portions\" and \"target_budget\"; use \"target_budget\" to allocate effects across targets by cost or \"portions\" to split discrete hits.");
            }

            if (action.Json.TryGetProperty("target_cost", out _) && !action.Json.TryGetProperty("target_budget", out _))
            {
                Error(action, "action.target-budget", "$.target_cost", "target_cost requires \"target_budget\" on the same action.");
            }

            if (action.Json.TryGetProperty("target_order", out _) && !action.Json.TryGetProperty("target_budget", out _))
            {
                Error(action, "action.target-budget", "$.target_order", "target_order requires \"target_budget\" on the same action.");
            }

            List<string> declaredActionParams = UseParameters(action);
            if (action.Json.TryGetProperty("shared_parameters", out JsonElement sharedParamsEl) && sharedParamsEl.ValueKind == JsonValueKind.Array)
            {
                HashSet<string> seenShared = new(StringComparer.Ordinal);
                int idx = 0;
                foreach (JsonElement item in sharedParamsEl.EnumerateArray())
                {
                    string name = item.GetString()!;
                    if (!declaredActionParams.Contains(name, StringComparer.Ordinal))
                    {
                        string known = declaredActionParams.Count == 0
                            ? "This action declares no parameters."
                            : $"Declared parameters: {string.Join(", ", declaredActionParams)}.";
                        Error(action, "action.shared-parameters", $"$.shared_parameters[{idx}]", $"'{name}' is not in this action's \"parameters\". {known}");
                    }
                    else if (!seenShared.Add(name))
                    {
                        Error(action, "action.shared-parameters", $"$.shared_parameters[{idx}]", $"'{name}' is listed more than once in \"shared_parameters\".");
                    }

                    idx++;
                }
            }

            if (action.Json.TryGetProperty("shared", out JsonElement sharedValuesEl) && sharedValuesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in sharedValuesEl.EnumerateObject())
                {
                    if (declaredActionParams.Contains(prop.Name, StringComparer.Ordinal))
                    {
                        Error(action, "action.shared", $"$.shared.{prop.Name}", $"'{prop.Name}' is already declared in \"parameters\"; use \"shared_parameters\": [\"{prop.Name}\"] to snapshot a parameter once per action use.");
                    }
                    else if (_rules.Expressions.TryGetValue((action, $"$.shared.{prop.Name}"), out CompiledExpression? sharedExpr)
                        && FirstTargetDependentRead(sharedExpr.Root) is string targetRead)
                    {
                        Error(action, "action.shared", $"$.shared.{prop.Name}", $"'{prop.Name}' is evaluated once per action use before per-target resolution, so it cannot read {targetRead}.");
                    }
                }
            }

            CheckActionLegalityExpression(action, "available", "availability");
            CheckActionLegalityExpression(action, "valid_target", "target legality");
            CheckActionLegalityExpression(action, "range", "range");
            CheckActionLegalityExpression(action, "portions", "portion count");
            CheckActionLegalityExpression(action, "swings", "swing count");
            CheckActionLegalityExpression(action, "target_cost", "target cost");

            WalkOperations(action, action.Json, "$");
        }

        foreach (Definition definition in _rules.Definitions.Where(definition => definition.Type is { } type
                     && (type == DefinitionTypes.Action || type == DefinitionTypes.Condition)))
        {
            CheckBudgetOperations(definition, definition.Json, "$", budget);
        }

        foreach (Definition definition in _rules.Definitions)
        {
            foreach (ReferenceSite site in definition.References)
            {
                if (definition.Type != DefinitionTypes.SoundCue
                    && definition.Type != DefinitionTypes.FxCue
                    && definition.Type != DefinitionTypes.Figure
                    && site.Kind is ReferenceKind { DefinitionType: "action" }
                    && site.JsonPath.EndsWith(".action", StringComparison.Ordinal)
                    && _rules.References.TryGetValue((definition, site.JsonPath), out Definition? action))
                {
                    string usePath = site.JsonPath[..^".action".Length];
                    CheckUse(definition, JsonAt(definition.Json, usePath), usePath, action);
                }
            }

            if (definition.Type == DefinitionTypes.Condition)
            {
                WalkOperations(definition, definition.Json, "$");
            }
        }
    }

    private void CheckCombatBehaviors()
    {
        foreach (Definition behavior in _rules.OfType(DefinitionTypes.CombatBehavior))
        {
            ModuleKind moduleKind = _manifests[behavior.Module].Kind;
            if (moduleKind is not (ModuleKind.Ruleset or ModuleKind.Extension))
            {
                Error(behavior, "behavior.module", "$",
                    $"Combat behavior definitions are reusable rules, so they belong in ruleset or extension modules; '{behavior.Module}' is a {ModuleKinds.Name(moduleKind)}. A campaign can assign a behavior by reference or require an extension that owns it.");
            }

            CheckBehaviorParameters(behavior);
            if (!behavior.Json.TryGetProperty("rules", out JsonElement rules) || rules.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            for (int index = 0; index < rules.GetArrayLength(); index++)
            {
                JsonElement rule = rules[index];
                if (rule.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string path = $"$.rules[{index}]";
                bool hasPriority = rule.TryGetProperty("priority", out _);
                bool hasScore = rule.TryGetProperty("score", out _);
                if (hasPriority && hasScore)
                {
                    Error(behavior, "behavior.policy", path, "A behavior rule chooses one ordering policy: give either \"priority\" or \"score\", not both.");
                }

                CheckBehaviorExpression(behavior, $"{path}.when", rule, "when", "a guard", rejectDice: true);
                CheckBehaviorExpression(behavior, $"{path}.priority", rule, "priority", "a priority", rejectDice: true);
                CheckBehaviorExpression(behavior, $"{path}.score", rule, "score", "a score", rejectDice: true);

                if (!rule.TryGetProperty("steps", out JsonElement steps) || steps.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                if (steps.GetArrayLength() == 0)
                {
                    Error(behavior, "behavior.steps", $"{path}.steps", "A behavior rule needs at least one action step; use fallback to end the turn when it has no useful action.");
                }

                for (int stepIndex = 0; stepIndex < steps.GetArrayLength(); stepIndex++)
                {
                    JsonElement step = steps[stepIndex];
                    if (step.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string stepPath = $"{path}.steps[{stepIndex}]";
                    CheckBehaviorExpression(behavior, $"{stepPath}.target_score", step, "target_score", "a target score", rejectDice: true);
                    CheckBehaviorSpell(behavior, step, stepPath);
                    if (step.TryGetProperty("destination", out JsonElement destination))
                    {
                        CheckBehaviorExpression(behavior, $"{stepPath}.destination.distance", destination, "distance", "a destination distance", rejectDice: true);
                    }
                }
            }

            CombatBehaviorProfile? profile = CombatBehaviorProfile.Build(_rules, behavior, _diagnostics);
            if (profile is not null && !_diagnostics.Any(diagnostic => BelongsTo(behavior, diagnostic)))
            {
                _rules.CombatBehaviors[behavior] = profile;
            }
        }
    }

    private static bool BelongsTo(Definition definition, ModuleDiagnostic diagnostic)
    {
        if (MatchesOrigin(definition.Module, definition.File, definition.RootPath, diagnostic))
        {
            return true;
        }

        if (definition.FieldOrigins is null)
        {
            return false;
        }

        return definition.FieldOrigins.Values.Any(origin =>
            origin.AttributeErrorsToOrigin && MatchesOrigin(origin.Module, origin.File, origin.RootPath, diagnostic));
    }

    private static bool MatchesOrigin(string module, string file, string rootPath, ModuleDiagnostic diagnostic)
    {
        if (diagnostic.Module != module || diagnostic.File != file)
        {
            return false;
        }

        if (rootPath == "$")
        {
            return true;
        }

        string? path = diagnostic.JsonPath;
        return path is not null
            && (path == rootPath
                || path.StartsWith($"{rootPath}.", StringComparison.Ordinal)
                || path.StartsWith($"{rootPath}[", StringComparison.Ordinal));
    }

    private void CheckBehaviorSpell(Definition behavior, JsonElement step, string stepPath)
    {
        string spellPath = $"{stepPath}.spell";
        if (!step.TryGetProperty("spell", out _)
            || !_rules.References.TryGetValue((behavior, spellPath), out Definition? spell)
            || !_rules.References.TryGetValue((behavior, $"{stepPath}.action.action"), out Definition? action))
        {
            return;
        }

        if (!spell.Json.TryGetProperty("effect", out JsonElement effect)
            || effect.ValueKind != JsonValueKind.Object)
        {
            Error(behavior, "behavior.spell", spellPath,
                $"Spell '{spell.QualifiedId}' has no combat effect. Give it an \"effect\" action use before assigning it to this behavior step.");
            return;
        }

        if (!_rules.References.TryGetValue((spell, "$.effect.action"), out Definition? effectAction))
        {
            return;
        }

        if (effectAction != action)
        {
            Error(behavior, "behavior.spell", spellPath,
                $"Spell '{spell.QualifiedId}' uses action '{effectAction.QualifiedId}', but this behavior step uses '{action.QualifiedId}'. Assign the spell to a step with the same action as its effect.");
        }
    }

    private void CheckBehaviorParameters(Definition behavior)
    {
        if (!behavior.Json.TryGetProperty("parameters", out JsonElement parameters)
            || parameters.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        HashSet<string> names = [];
        Dictionary<string, List<string>> dependencies = [];
        foreach (JsonProperty parameter in parameters.EnumerateObject())
        {
            if (!names.Add(parameter.Name) || !DefinitionIds.IsValid(parameter.Name))
            {
                Error(behavior, "behavior.parameter", $"$.parameters.{parameter.Name}",
                    $"'{parameter.Name}' is not a unique behavior parameter ID. Use {DefinitionIds.FormatDescription}.");
            }

            CheckBehaviorExpression(behavior, $"$.parameters.{parameter.Name}", parameters, parameter.Name, "a parameter", rejectDice: true);
            if (_rules.TryExpression(behavior, $"$.parameters.{parameter.Name}", out CompiledExpression? expression)
                && expression is not null)
            {
                dependencies[parameter.Name] = BehaviorReferences(expression.Root).Distinct(StringComparer.Ordinal).ToList();
            }
        }

        CheckBehaviorParameterCycles(behavior, dependencies);
    }

    private void CheckBehaviorParameterCycles(Definition behavior, IReadOnlyDictionary<string, List<string>> dependencies)
    {
        Dictionary<string, int> marks = [];
        HashSet<string> reported = new(StringComparer.Ordinal);

        foreach (string parameter in dependencies.Keys)
        {
            Visit(parameter, []);
        }

        void Visit(string parameter, List<string> path)
        {
            if (marks.TryGetValue(parameter, out int mark))
            {
                if (mark == 1 && reported.Add(parameter))
                {
                    int start = path.IndexOf(parameter);
                    IEnumerable<string> cycle = start >= 0
                        ? path.Skip(start).Append(parameter)
                        : [parameter, parameter];
                    Error(behavior, "behavior.parameter", $"$.parameters.{parameter}",
                        $"Behavior parameter expressions form a cycle ({string.Join(" -> ", cycle)}). Reference a self, target, combat field, or a non-cyclic parameter instead.");
                }

                return;
            }

            marks[parameter] = 1;
            path.Add(parameter);
            if (dependencies.TryGetValue(parameter, out List<string>? references))
            {
                foreach (string reference in references.Where(dependencies.ContainsKey))
                {
                    Visit(reference, path);
                }
            }

            path.RemoveAt(path.Count - 1);
            marks[parameter] = 2;
        }
    }

    private void CheckBehaviorExpression(Definition behavior, string path, JsonElement owner, string field, string what, bool rejectDice)
    {
        if (!owner.TryGetProperty(field, out _)
            || !_rules.TryExpression(behavior, path, out CompiledExpression? expression)
            || expression is null)
        {
            return;
        }

        if (rejectDice && ContainsDice(expression.Root))
        {
            Error(behavior, "behavior.random", path,
                $"A combat behavior {what} must be deterministic while candidates are inspected; remove dice and use a committed action/check for randomness.");
        }
    }

    private void CheckActionLegalityExpression(Definition action, string field, string what)
    {
        string path = $"$.{field}";
        if (!action.Json.TryGetProperty(field, out _)
            || !_rules.TryExpression(action, path, out CompiledExpression? expression)
            || expression is null
            || !ContainsDice(expression.Root))
        {
            return;
        }

        Error(action, "action.random", path,
            $"An action's {what} must be deterministic while legal choices are inspected; remove dice from this field. Randomness belongs in max_targets, target_budget, checks or operations after the choice is committed.");
    }

    internal static bool ContainsDice(Expr expression)
    {
        return expression switch
        {
            DiceLiteral => true,
            UnaryExpr unary => ContainsDice(unary.Operand),
            BinaryExpr binary => ContainsDice(binary.Left) || ContainsDice(binary.Right),
            ConditionalExpr conditional => ContainsDice(conditional.Condition) || ContainsDice(conditional.Then) || ContainsDice(conditional.Else),
            CallExpr call => call.Function is "roll" or "roll_keep" or "roll_count" or "roll_explode" or "roll_fudge" or "roll_pool"
                || call.Arguments.Any(ContainsDice),
            _ => false,
        };
    }

    private static IEnumerable<string> BehaviorReferences(Expr expression)
    {
        return expression switch
        {
            PathExpr path when path.Root == "behavior" => [path.Name],
            UnaryExpr unary => BehaviorReferences(unary.Operand),
            BinaryExpr binary => BehaviorReferences(binary.Left).Concat(BehaviorReferences(binary.Right)),
            ConditionalExpr conditional => BehaviorReferences(conditional.Condition)
                .Concat(BehaviorReferences(conditional.Then))
                .Concat(BehaviorReferences(conditional.Else)),
            CallExpr call => call.Arguments.SelectMany(BehaviorReferences),
            _ => [],
        };
    }

    private static bool ContainsOperation(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == name)
            {
                return true;
            }

            return element.EnumerateObject().Any(property => ContainsOperation(property.Value, name));
        }

        return element.ValueKind == JsonValueKind.Array && element.EnumerateArray().Any(item => ContainsOperation(item, name));
    }

    private bool IsReactionAction(Definition action)
    {
        return _rules.OfType(DefinitionTypes.Reaction).Any(reaction =>
            _rules.References.TryGetValue((reaction, "$.use.action"), out Definition? referenced) && referenced == action);
    }

    private void CheckBudgetOperations(Definition definition, JsonElement element, string path, HashSet<string> budget)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "grant_budget"
                && element.TryGetProperty("budget", out JsonElement budgetId) && !budget.Contains(budgetId.GetString()!))
            {
                string known = budget.Count == 0 ? "No combat definition declares a budget." : $"Budget IDs: {string.Join(", ", budget.Order(StringComparer.Ordinal))}.";
                Error(definition, "operation.grant-budget", $"{path}.budget", $"'{budgetId.GetString()}' is not a budget in any combat definition. {known}");
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                CheckBudgetOperations(definition, property.Value, $"{path}.{property.Name}", budget);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                CheckBudgetOperations(definition, item, $"{path}[{index}]", budget);
                index++;
            }
        }
    }
}
