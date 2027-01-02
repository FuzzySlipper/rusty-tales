using RustyTales.Core.Definitions;
using RustyTales.Core.Expressions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Rules;

/// <summary>
/// Type-checks one expression against a rule set; throws
/// <see cref="ExpressionException"/> at the first problem. Records the table
/// each <c>table()</c> call names.
/// </summary>
internal sealed class ExpressionChecker(
    RuleSet rules,
    string module,
    Roots roots,
    IReadOnlyList<string> useParameters,
    IReadOnlyList<string> conditionValues,
    Func<Definition, ExprType?> derivedType,
    Func<Definition, bool> isInferring,
    IReadOnlyList<string>? behaviorParameters = null,
    Generation.GenNames? genNames = null)
{
    private readonly IReadOnlyList<string> _behaviorParameters = behaviorParameters ?? [];
    private readonly Generation.GenNames _genNames = genNames ?? Generation.GenNames.None;

    public Dictionary<Expr, CompiledTable> Tables { get; } = new(ReferenceEqualityComparer.Instance);

    public ExprType Check(Expr expr)
    {
        switch (expr)
        {
            case NumberLiteral or DiceLiteral:
                return ExprType.Number;
            case BooleanLiteral:
                return ExprType.Boolean;
            case TextLiteral:
                return ExprType.Text;
            case PathExpr path:
                return CheckPath(path);
            case NameExpr name:
                throw new ExpressionException(
                    $"'{name.Name}' is not a value. Read a stat as self.{name.Name}, write text in quotes ('{name.Name}'), or call a function like {name.Name}(...).",
                    name.Column);
            case UnaryExpr unary:
                return CheckUnary(unary);
            case BinaryExpr binary:
                return CheckBinary(binary);
            case ConditionalExpr conditional:
                return CheckConditional(conditional);
            case CallExpr call:
                return CheckCall(call);
            default:
                throw new InvalidOperationException($"Unhandled expression {expr}.");
        }
    }

    /// <summary>The type of item.state.&lt;key&gt;: a built-in key, or an item_state the module can see.</summary>
    private ExprType CheckItemState(string key, int column)
    {
        if (Characters.ItemStates.BuiltIn.TryGetValue(key, out ExprType builtIn))
        {
            return builtIn;
        }

        if (!rules.ItemStates.TryGetValue(key, out Definition? state))
        {
            List<string> known = [.. Characters.ItemStates.BuiltIn.Keys, .. rules.ItemStates.Keys.Order(StringComparer.Ordinal)];
            throw new ExpressionException($"'{key}' is not item state. Item state: {string.Join(", ", known)}. Declare it with an item_state definition and list it in the items' \"state\".", column);
        }

        if (!rules.VisibleModules[module].Contains(state.Module))
        {
            throw new ExpressionException($"Item state '{key}' belongs to module '{state.Module}', which '{module}' does not require. Add it to requires.", column);
        }

        ExprTypes.TryParse(state.Json.GetProperty("value_type").GetString()!, out ExprType type);
        return type;
    }

    private ExprType CheckPath(PathExpr path)
    {
        Roots root = path.Root switch
        {
            "self" => Roots.Self,
            "target" => Roots.Target,
            "use" => Roots.Use,
            "check" => Roots.Check,
            "campaign" => Roots.Campaign,
            "area" => Roots.Area,
            "class" => Roots.Class,
            "outer" => Roots.Outer,
            "condition" => Roots.Condition,
            "item" => Roots.Item,
            "combat" => Roots.Combat,
            "behavior" => Roots.Behavior,
            "gen" => Roots.Gen,
            "cell" => Roots.Cell,
            "hit" => Roots.Hit,
            "skill" => Roots.Skill,
            "action" => Roots.Action,
            "spell" => Roots.Spell,
            _ => Roots.None,
        };
        if (root == Roots.None)
        {
            throw new ExpressionException($"'{path.Root}' is not something an expression can read. Reads are self.<stat>, target.<stat>, self.condition.<id>, self.tag.<tag>, self.rolled.<check>, use.<parameter>, behavior.<parameter>, check.<result>, outer.<result>, campaign.var.<name>, class.level, condition.<value>, item.<field>, item.tag.<tag>, item.state.<key>, combat.<field>, and in generators gen.<field> and cell.<field>.", path.Column);
        }

        if (!roots.HasFlag(root))
        {
            string allowed = new ExpressionKind(null, roots).Describe();
            throw new ExpressionException($"'{path.Root}.{path.Name}' isn't available here; this field is an {allowed}.", path.Column);
        }

        if (root == Roots.Gen)
        {
            return _genNames.CheckGen(path);
        }

        if (root == Roots.Cell)
        {
            return _genNames.CheckCell(path);
        }

        if (root == Roots.Hit)
        {
            return path.Name switch
            {
                "location" => ExprType.Text,
                "defense" => ExprType.Number,
                _ => throw new ExpressionException($"'hit.{path.Name}' is not a hit-location field. Fields: hit.location (text), hit.defense (number).", path.Column),
            };
        }

        if (root == Roots.Use)
        {
            if (!useParameters.Contains(path.Name))
            {
                string known = useParameters.Count == 0 ? "This action has no parameters." : $"Parameters: {string.Join(", ", useParameters)}.";
                throw new ExpressionException($"'{path.Name}' is not a parameter of this action. {known} Declare it in the action's \"parameters\".", path.Column);
            }

            return ExprType.Number;
        }

        if (root == Roots.Behavior)
        {
            if (!_behaviorParameters.Contains(path.Name))
            {
                string known = _behaviorParameters.Count == 0 ? "This behavior has no parameters." : $"It reads: {string.Join(", ", _behaviorParameters)}.";
                throw new ExpressionException($"'{path.Name}' is not a parameter of this behavior. {known} Declare it in the behavior's \"parameters\".", path.Column);
            }

            return path.Name == "squad_stance" ? ExprType.Text : ExprType.Number;
        }

        if (root is Roots.Campaign or Roots.Area)
        {
            if (root == Roots.Area && path.Key is null && path.Name == "id")
            {
                return ExprType.Text;
            }

            if (root == Roots.Area && path.Key is string edgeKey && path.Name is "edge" or "edge_open")
            {
                if (!DefinitionIds.IsValid(edgeKey))
                {
                    throw new ExpressionException($"'{edgeKey}' is not a valid edge ID. Use {DefinitionIds.FormatDescription}.", path.Column);
                }

                return path.Name == "edge_open" ? ExprType.Boolean : ExprType.Text;
            }

            if (root == Roots.Campaign && path.Key is null)
            {
                return path.Name switch
                {
                    "steps" or "turns" or "days" or "hour" or "minute" or "day" or "month" or "year" or "selected_member" => ExprType.Number,
                    "is_day" => ExprType.Boolean,
                    "date" or "transport" or "selected_member_id" => ExprType.Text,
                    _ => throw new ExpressionException($"'campaign.{path.Name}' is not something a campaign gives. Read campaign.var.<name>, campaign.steps, campaign.turns, campaign.days, campaign.hour, campaign.minute, campaign.day, campaign.month, campaign.year, campaign.is_day, campaign.date, campaign.transport, campaign.selected_member or campaign.selected_member_id.", path.Column),
                };
            }

            string variableName = path.Key ?? path.Name;
            Dictionary<string, Definition> variables = root == Roots.Campaign ? rules.Variables : rules.AreaVariables;
            string scope = root == Roots.Campaign ? "campaign" : "area";
            if (!variables.TryGetValue(variableName, out Definition? variable))
            {
                string known = variables.Count == 0 ? $"No {scope} variables are declared." : $"{scope} variables: {string.Join(", ", variables.Keys.Order(StringComparer.Ordinal))}.";
                string missing = root == Roots.Campaign
                    ? $"'{variableName}' is not a declared variable. {known} Declare it with a variable definition whose scope is 'campaign'."
                    : $"'{variableName}' is not a declared area variable. {known} Declare it with a variable definition whose scope is 'area'.";
                throw new ExpressionException(missing, path.Column);
            }

            if (!rules.VisibleModules[module].Contains(variable.Module))
            {
                throw new ExpressionException($"Variable '{variableName}' belongs to module '{variable.Module}', which '{module}' does not require. Add it to requires.", path.Column);
            }

            ExprTypes.TryParse(variable.Json.GetProperty("value_type").GetString()!, out ExprType variableType);
            return variableType;
        }

        if (root == Roots.Skill)
        {
            return path.Name switch
            {
                "level" or "tier" or "next_level" => ExprType.Number,
                _ => throw new ExpressionException($"'skill.{path.Name}' is not a ranked skill read. Read skill.level, skill.tier, or skill.next_level.", path.Column),
            };
        }

        if (root == Roots.Action)
        {
            return path.Name switch
            {
                "charge" or "held_ms" => ExprType.Number,
                _ => throw new ExpressionException($"'action.{path.Name}' is not an action read. Read action.charge (0 to 1 charge fraction) or action.held_ms (milliseconds held in windup).", path.Column),
            };
        }

        if (root == Roots.Spell)
        {
            return path.Name switch
            {
                "power" or "max_power" or "level" => ExprType.Number,
                "id" or "school" => ExprType.Text,
                _ => throw new ExpressionException($"'spell.{path.Name}' is not a spell cast read. Read spell.power, spell.max_power, spell.level, spell.id, or spell.school.", path.Column),
            };
        }

        if (root == Roots.Class)
        {
            return path.Name switch
            {
                "level" => ExprType.Number,
                "id" => ExprType.Text,
                _ => throw new ExpressionException($"'class.{path.Name}' is not something a class can give. Read class.level (the creature's level in that class) or class.id (its ID).", path.Column),
            };
        }

        if (root == Roots.Combat)
        {
            if (path.Key is string effectTag && path.Name == "effect")
            {
                if (!DefinitionIds.IsValid(effectTag))
                {
                    throw new ExpressionException($"'{effectTag}' is not a valid combat effect tag. Use {DefinitionIds.FormatDescription}.", path.Column);
                }

                return ExprType.Number;
            }

            return path.Name switch
            {
                "round" or "tick" or "slot" or "distance" or "nearest" or "allies_near"
                    or "side_count" or "side_initial" or "side_defeated" or "side_casualty_fraction"
                    or "side_hp" or "side_max_hp" or "side_hp_fraction"
                    or "foe_count" or "foe_initial" or "foe_defeated"
                    or "foe_hp" or "foe_max_hp" or "foe_hp_fraction" => ExprType.Number,
                "surprise_round" or "sight" or "leader_down" => ExprType.Boolean,
                "effect" => throw new ExpressionException("Read timed combat effect power as combat.effect.<tag>.", path.Column),
                _ => throw new ExpressionException($"'combat.{path.Name}' is not something a fight gives. Read combat.round, combat.tick, combat.slot, combat.surprise_round, combat.effect.<tag>, combat.distance, combat.sight, combat.nearest, combat.allies_near, combat.side_count, combat.side_initial, combat.side_defeated, combat.side_casualty_fraction, combat.side_hp, combat.side_max_hp, combat.side_hp_fraction, combat.foe_count, combat.foe_initial, combat.foe_defeated, combat.foe_hp, combat.foe_max_hp, combat.foe_hp_fraction or combat.leader_down.", path.Column),
            };
        }

        if (root == Roots.Item)
        {
            if (path.Key is string itemTag && path.Name == "tag")
            {
                if (!DefinitionIds.IsValid(itemTag))
                {
                    throw new ExpressionException($"'{itemTag}' is not a valid tag. Use {DefinitionIds.FormatDescription}.", path.Column);
                }

                return ExprType.Boolean;
            }

            if (path.Key is string stateKey && path.Name == "state")
            {
                return CheckItemState(stateKey, path.Column);
            }

            if (path.Key is string propKey && path.Name is "prop" or "prop_text" or "prop_flag")
            {
                if (!DefinitionIds.IsValid(propKey))
                {
                    throw new ExpressionException($"'{propKey}' is not a valid item property key. Use {DefinitionIds.FormatDescription}.", path.Column);
                }

                return path.Name switch
                {
                    "prop" => ExprType.Number,
                    "prop_text" => ExprType.Text,
                    _ => ExprType.Boolean,
                };
            }

            return path.Name switch
            {
                "id" or "name" or "unknown_name" or "display_name" or "kind" or "owner" => ExprType.Text,
                "weight" or "cost" or "count" or "level" => ExprType.Number,
                "tag" => throw new ExpressionException("Read an item's tags as item.tag.<tag>.", path.Column),
                "state" => throw new ExpressionException("Read a copy's state as item.state.<key>.", path.Column),
                "prop" => throw new ExpressionException("Read a copy's numeric prop as item.prop.<key>.", path.Column),
                "prop_text" => throw new ExpressionException("Read a copy's text prop as item.prop_text.<key>.", path.Column),
                "prop_flag" => throw new ExpressionException("Read a copy's boolean prop as item.prop_flag.<key>.", path.Column),
                _ => throw new ExpressionException($"'item.{path.Name}' is not something an item gives. Read item.id, item.name, item.unknown_name, item.display_name, item.kind, item.owner, item.weight, item.cost, item.count, item.level, item.tag.<tag>, item.state.<key>, item.prop.<key>, item.prop_text.<key> or item.prop_flag.<key>.", path.Column),
            };
        }

        if (root == Roots.Condition)
        {
            if (!conditionValues.Contains(path.Name))
            {
                string known = conditionValues.Count == 0 ? "This condition declares no values." : $"Its values: {string.Join(", ", conditionValues)}.";
                throw new ExpressionException($"'{path.Name}' is not a value of this condition. {known} Declare it in the condition's \"values\".", path.Column);
            }

            return ExprType.Number;
        }

        if (root is Roots.Check or Roots.Outer)
        {
            if (!RuleSet.CheckFields.Contains(path.Name))
            {
                throw new ExpressionException($"'{path.Root}.{path.Name}' is not a check result. Results: {string.Join(", ", RuleSet.CheckFields)}.", path.Column);
            }

            return ExprType.Number;
        }

        if (path.Key is string checkId && path.Name == "rolled")
        {
            if (rules.Find(DefinitionTypes.Check, checkId, out string? missing) is not Definition check)
            {
                throw new ExpressionException($"{path.Root}.rolled.{checkId}: {missing}", path.Column);
            }

            if (!rules.VisibleModules[module].Contains(check.Module))
            {
                throw new ExpressionException($"Check '{checkId}' belongs to module '{check.Module}', which '{module}' does not require. Add it to requires.", path.Column);
            }

            return ExprType.Number;
        }

        if (path.Key is string creatureTag && path.Name == "tag")
        {
            if (!DefinitionIds.IsValid(creatureTag))
            {
                throw new ExpressionException($"'{creatureTag}' is not a valid tag. Use {DefinitionIds.FormatDescription}.", path.Column);
            }

            return ExprType.Boolean;
        }

        if (path.Key is string creatureTrait && path.Name == "trait")
        {
            if (!DefinitionIds.IsValid(creatureTrait))
            {
                throw new ExpressionException($"'{creatureTrait}' is not a valid trait ID. Use {DefinitionIds.FormatDescription}.", path.Column);
            }

            return ExprType.Text;
        }

        if (path.Key is string combatEffectTag && path.Name == "combat_effect")
        {
            if (!DefinitionIds.IsValid(combatEffectTag))
            {
                throw new ExpressionException($"'{combatEffectTag}' is not a valid combat effect tag. Use {DefinitionIds.FormatDescription}.", path.Column);
            }

            return ExprType.Number;
        }

        if (path.Key is string conditionId)
        {
            if (rules.Find(DefinitionTypes.Condition, conditionId, out string? problem) is not Definition condition)
            {
                throw new ExpressionException($"{path.Root}.condition.{conditionId}: {problem}", path.Column);
            }

            if (!rules.VisibleModules[module].Contains(condition.Module))
            {
                throw new ExpressionException($"Condition '{conditionId}' belongs to module '{condition.Module}', which '{module}' does not require. Add it to requires.", path.Column);
            }

            return ExprType.Boolean;
        }

        if (path.Name == "tag")
        {
            throw new ExpressionException($"Read creature tags as {path.Root}.tag.<tag>.", path.Column);
        }

        if (path.Name == "trait")
        {
            throw new ExpressionException($"Read creature traits as {path.Root}.trait.<id>.", path.Column);
        }

        if (path.Name == "combat_effect")
        {
            throw new ExpressionException($"Read timed combat effect power as {path.Root}.combat_effect.<tag>.", path.Column);
        }

        if (RuleSet.BuiltInStats.TryGetValue(path.Name, out ExprType builtIn))
        {
            return builtIn;
        }

        if (rules.TryTrack(path.Name, out _, out _))
        {
            return ExprType.Number;
        }

        if (!rules.Stats.TryGetValue(path.Name, out Stat? stat))
        {
            throw new ExpressionException($"'{path.Name}' is not a stat. Built in: {string.Join(", ", RuleSet.BuiltInStats.Keys)}. {rules.StatList(false)}", path.Column);
        }

        if (stat.IsAttribute)
        {
            return ExprType.Number;
        }

        ExprType? type = derivedType(stat.Definition);
        if (type is null)
        {
            string why = isInferring(stat.Definition)
                ? $"Derived value '{stat.Id}' depends on itself. Break the loop between the derived values involved."
                : $"Derived value '{stat.Id}' has an error of its own; fix that first.";
            throw new ExpressionException(why, path.Column);
        }

        return type.Value;
    }

    private ExprType CheckUnary(UnaryExpr unary)
    {
        ExprType operand = Check(unary.Operand);
        ExprType needed = unary.Operator == "not" ? ExprType.Boolean : ExprType.Number;
        Expect(operand, needed, unary.Column, $"'{unary.Operator}'");
        return needed;
    }

    private ExprType CheckBinary(BinaryExpr binary)
    {
        ExprType left = Check(binary.Left);
        ExprType right = Check(binary.Right);
        switch (binary.Operator)
        {
            case "+":
                if (left == ExprType.Text && right == ExprType.Text)
                {
                    return ExprType.Text;
                }

                Expect(left, ExprType.Number, binary.Column, "'+'");
                Expect(right, ExprType.Number, binary.Column, "'+'");
                return ExprType.Number;
            case "-" or "*" or "/" or "%":
                Expect(left, ExprType.Number, binary.Column, $"'{binary.Operator}'");
                Expect(right, ExprType.Number, binary.Column, $"'{binary.Operator}'");
                return ExprType.Number;
            case "<" or "<=" or ">" or ">=":
                Expect(left, ExprType.Number, binary.Column, $"'{binary.Operator}'");
                Expect(right, ExprType.Number, binary.Column, $"'{binary.Operator}'");
                return ExprType.Boolean;
            case "==" or "!=":
                if (left != right)
                {
                    throw new ExpressionException(
                        $"'{binary.Operator}' compares values of one type, but this compares a {ExprTypes.Name(left)} with a {ExprTypes.Name(right)}.",
                        binary.Column);
                }

                return ExprType.Boolean;
            default:
                Expect(left, ExprType.Boolean, binary.Column, $"'{binary.Operator}'");
                Expect(right, ExprType.Boolean, binary.Column, $"'{binary.Operator}'");
                return ExprType.Boolean;
        }
    }

    private ExprType CheckConditional(ConditionalExpr conditional)
    {
        Expect(Check(conditional.Condition), ExprType.Boolean, conditional.Column, "the condition after 'if'");
        ExprType then = Check(conditional.Then);
        ExprType otherwise = Check(conditional.Else);
        if (then != otherwise)
        {
            throw new ExpressionException(
                $"Both branches of 'if' must give the same type, but 'then' gives a {ExprTypes.Name(then)} and 'else' a {ExprTypes.Name(otherwise)}.",
                conditional.Column);
        }

        return then;
    }

    private ExprType CheckCall(CallExpr call)
    {
        ExpressionFunction? function = ExpressionFunctions.Find(call.Function);
        if (function is null)
        {
            throw new ExpressionException(
                $"'{call.Function}' is not a function. Functions: {string.Join(", ", ExpressionFunctions.All.Select(f => f.Name))}.",
                call.Column);
        }

        if (function.Name == "table")
        {
            return CheckTable(call);
        }

        if (!roots.HasFlag(function.Needs))
        {
            string why = function.Needs == Roots.Self ? "can't read self" : "isn't a campaign expression";
            throw new ExpressionException($"{function.Name}() {function.Reading}, but this field {why}.", call.Column);
        }

        if (call.Arguments.Count < function.MinArguments || call.Arguments.Count > function.MaxArguments)
        {
            throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
        }

        for (int i = 0; i < call.Arguments.Count; i++)
        {
            CheckArgument(function, function.Arguments[Math.Min(i, function.Arguments.Count - 1)], call.Arguments[i]);
        }

        return function.Returns!.Value;
    }

    private void CheckArgument(ExpressionFunction function, ExpressionArgument argument, Expr given)
    {
        ExprType type = argument.Inside == Roots.None ? Check(given) : CheckInside(argument.Inside, given);
        if (argument.Type is ExprType needed)
        {
            Expect(type, needed, given.Column, $"{function.Name}()");
        }
        else if (type == ExprType.Boolean)
        {
            throw new ExpressionException($"{function.Name}() needs text or a number, but got a {ExprTypes.Name(type)}.", given.Column);
        }
    }

    /// <summary>Checks an argument worked out once for each class, item or member, which may read that one through <paramref name="inside"/>.</summary>
    private ExprType CheckInside(Roots inside, Expr given)
    {
        ExpressionChecker inner = new(rules, module, roots | inside, useParameters, conditionValues, derivedType, isInferring, _behaviorParameters, _genNames);
        ExprType type = inner.Check(given);
        foreach ((Expr expr, CompiledTable table) in inner.Tables)
        {
            Tables[expr] = table;
        }

        return type;
    }

    private ExprType CheckTable(CallExpr call)
    {
        if (call.Arguments.Count == 0 || call.Arguments[0] is not NameExpr name)
        {
            throw new ExpressionException("table() needs a table ID first, like table(str_to_hit, self.str).", call.Column);
        }

        Definition definition = ResolveTable(name.Name, name.Column);
        CompiledTable table = rules.Tables[definition];
        int keyCount = call.Arguments.Count - 1;
        if (keyCount != table.KeyTypes.Count)
        {
            throw new ExpressionException(
                $"Table '{name.Name}' has {table.KeyTypes.Count} key{(table.KeyTypes.Count == 1 ? "" : "s")} ({string.Join(", ", table.KeyNames)}), but {keyCount} {(keyCount == 1 ? "was" : "were")} given.",
                call.Column);
        }

        for (int i = 0; i < keyCount; i++)
        {
            Expr argument = call.Arguments[i + 1];
            Expect(Check(argument), table.KeyTypes[i], argument.Column, $"key '{table.KeyNames[i]}' of table '{name.Name}'");
        }

        Tables[call] = table;
        return table.ValueType;
    }

    private static void Expect(ExprType actual, ExprType needed, int column, string what)
    {
        if (actual != needed)
        {
            throw new ExpressionException($"{what} needs a {ExprTypes.Name(needed)}, but got a {ExprTypes.Name(actual)}.", column);
        }
    }

    private Definition ResolveTable(string text, int column)
    {
        int colon = text.IndexOf(':', StringComparison.Ordinal);
        string target = colon < 0 ? module : text[..colon];
        string id = colon < 0 ? text : text[(colon + 1)..];
        if (!rules.VisibleModules[module].Contains(target))
        {
            throw new ExpressionException($"'{text}' refers to module '{target}', which '{module}' does not require. Add it to requires.", column);
        }

        if (rules.ByKey.TryGetValue((DefinitionTypes.Table.Name, target, id), out Definition? table))
        {
            return table;
        }

        List<string> known = rules.OfType(DefinitionTypes.Table).Where(definition => definition.Module == target).Select(definition => definition.Id).ToList();
        string list = known.Count == 0 ? $"'{target}' has no tables." : $"Tables in '{target}': {string.Join(", ", known)}.";
        throw new ExpressionException($"There is no table '{id}' in module '{target}'. {list}", column);
    }
}
