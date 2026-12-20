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
                    "steps" or "turns" or "days" or "hour" or "minute" or "day" or "month" or "year" => ExprType.Number,
                    "is_day" => ExprType.Boolean,
                    "date" or "transport" => ExprType.Text,
                    _ => throw new ExpressionException($"'campaign.{path.Name}' is not something a campaign gives. Read campaign.var.<name>, campaign.steps, campaign.turns, campaign.days, campaign.hour, campaign.minute, campaign.day, campaign.month, campaign.year, campaign.is_day, campaign.date or campaign.transport.", path.Column),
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
                "round" or "tick" or "slot" or "distance" or "nearest" or "allies_near" => ExprType.Number,
                "surprise_round" or "sight" => ExprType.Boolean,
                "effect" => throw new ExpressionException("Read timed combat effect power as combat.effect.<tag>.", path.Column),
                _ => throw new ExpressionException($"'combat.{path.Name}' is not something a fight gives. Read combat.round, combat.tick, combat.slot, combat.surprise_round, combat.effect.<tag>, combat.distance (self to target, in cells), combat.sight (whether self can see target), combat.nearest (self to its nearest enemy) or combat.allies_near (self's allies within 1 cell of target).", path.Column),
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

            return path.Name switch
            {
                "id" or "name" or "kind" or "owner" => ExprType.Text,
                "weight" or "cost" or "count" or "level" => ExprType.Number,
                "tag" => throw new ExpressionException("Read an item's tags as item.tag.<tag>.", path.Column),
                "state" => throw new ExpressionException("Read a copy's state as item.state.<key>.", path.Column),
                _ => throw new ExpressionException($"'item.{path.Name}' is not something an item gives. Read item.id, item.name, item.kind, item.owner, item.weight, item.cost, item.count, item.level, item.tag.<tag> or item.state.<key>.", path.Column),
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

        if (function.Name is "class_min" or "class_max" or "class_sum")
        {
            return CheckEachClass(call, function);
        }

        if (function.Name is "equipped" or "equipped_sum" or "carried")
        {
            return CheckEquipped(call, function);
        }

        if (function.Name is "skill_level" or "skill_tier" or "pool_current" or "pool_max")
        {
            if (call.Arguments.Count != 1)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            if (!roots.HasFlag(Roots.Self))
            {
                throw new ExpressionException($"{function.Name}() reads self's ranked skills, but this field can't read self.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, $"{function.Name}()");
            return ExprType.Number;
        }

        if (function.Name == "party_count")
        {
            return CheckPartyCount(call, function);
        }

        if (function.Name == "party_size")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("party_size() reads the active campaign party, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count != 0)
            {
                throw new ExpressionException($"{function.Signature} takes no arguments, but got {call.Arguments.Count}.", call.Column);
            }

            return ExprType.Number;
        }

        if (function.Name == "party_facing")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("party_facing() reads the active campaign party facing, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count != 0)
            {
                throw new ExpressionException($"{function.Signature} takes no arguments, but got {call.Arguments.Count}.", call.Column);
            }

            return ExprType.Text;
        }

        if (function.Name is "actor_present" or "actor_area" or "actor_position" or "actor_x" or "actor_y")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException($"{function.Name}() reads campaign actor schedules, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count < function.MinArguments || call.Arguments.Count > function.MaxArguments)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            foreach (Expr argument in call.Arguments)
            {
                Expect(Check(argument), ExprType.Text, argument.Column, $"{function.Name}()");
            }

            return function.Name switch
            {
                "actor_present" => ExprType.Boolean,
                "actor_x" or "actor_y" => ExprType.Number,
                _ => ExprType.Text,
            };
        }

        if (function.Name is "owner_of" or "owned_by_party" or "owned_by_faction")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException($"{function.Name}() reads world ownership, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count < function.MinArguments || call.Arguments.Count > function.MaxArguments)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            foreach (Expr argument in call.Arguments)
            {
                Expect(Check(argument), ExprType.Text, argument.Column, $"{function.Name}()");
            }

            return function.Name == "owner_of" ? ExprType.Text : ExprType.Boolean;
        }

        if (function.Name == "witnesses")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("witnesses() reads campaign area witnesses, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is < 1 or > 2)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Number, call.Arguments[0].Column, "witnesses()");
            if (call.Arguments.Count == 2)
            {
                Expect(Check(call.Arguments[1]), ExprType.Boolean, call.Arguments[1].Column, "witnesses()");
            }

            return ExprType.Number;
        }

        if (function.Name == "in_sight")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("in_sight() reads campaign actor line of sight, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count != 1)
            {
                throw new ExpressionException($"{function.Signature} takes 1 argument, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "in_sight()");
            return ExprType.Boolean;
        }

        if (function.Name is "actor_state" or "actor_flag" or "actor_note")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException($"{function.Name}() reads per-actor memory, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count != 2)
            {
                throw new ExpressionException($"{function.Signature} takes 2 arguments, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, $"{function.Name}()");
            Expect(Check(call.Arguments[1]), ExprType.Text, call.Arguments[1].Column, $"{function.Name}()");
            return function.Name switch
            {
                "actor_state" => ExprType.Number,
                "actor_flag" => ExprType.Boolean,
                _ => ExprType.Text,
            };
        }

        if (function.Name is "script_state" or "script_number" or "script_flag")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException($"{function.Name}() reads module script state, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count != 2)
            {
                throw new ExpressionException($"{function.Signature} takes 2 arguments, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, $"{function.Name}()");
            Expect(Check(call.Arguments[1]), ExprType.Text, call.Arguments[1].Column, $"{function.Name}()");
            return function.Name switch
            {
                "script_number" => ExprType.Number,
                "script_flag" => ExprType.Boolean,
                _ => ExprType.Text,
            };
        }

        if (function.Name is "map_get" or "map_has" or "map_count" or "bit_test" or "bit_count" or "bit_first")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException($"{function.Name}() reads persistent campaign keyed state, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count < function.MinArguments || call.Arguments.Count > function.MaxArguments)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, $"{function.Name}()");
            Expect(Check(call.Arguments[1]), ExprType.Text, call.Arguments[1].Column, $"{function.Name}()");
            if (function.Name is "map_get" or "map_has")
            {
                ExprType keyType = Check(call.Arguments[2]);
                if (keyType is not (ExprType.Text or ExprType.Number))
                {
                    throw new ExpressionException($"{function.Name}() key must be text or a number, but got {keyType}.", call.Arguments[2].Column);
                }

                if (function.Name == "map_get" && call.Arguments.Count == 4)
                {
                    Expect(Check(call.Arguments[3]), ExprType.Number, call.Arguments[3].Column, $"{function.Name}()");
                }
            }
            else if (function.Name == "bit_test")
            {
                Expect(Check(call.Arguments[2]), ExprType.Number, call.Arguments[2].Column, $"{function.Name}()");
            }

            return function.Name is "map_has" or "bit_test" ? ExprType.Boolean : ExprType.Number;
        }

        if (function.Name == "fault_count")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("fault_count() reads campaign faults, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count > 1)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            if (call.Arguments.Count == 1)
            {
                Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "fault_count()");
            }

            return ExprType.Number;
        }

        if (function.Name is "speaker_id" or "speaker_faction" or "speaker_roaming_party")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException($"{function.Name}() reads active speaker context, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count != 0)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            return ExprType.Text;
        }

        if (function.Name == "speaker_attitude")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("speaker_attitude() reads persisted speaker attitude, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count > 1)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            if (call.Arguments.Count == 1)
            {
                Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "speaker_attitude()");
            }

            return ExprType.Number;
        }

        if (function.Name == "topic_asked")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("topic_asked() reads per-speaker topic memory, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is < 1 or > 2)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "topic_asked()");
            if (call.Arguments.Count == 2)
            {
                Expect(Check(call.Arguments[1]), ExprType.Text, call.Arguments[1].Column, "topic_asked()");
            }

            return ExprType.Boolean;
        }

        if (function.Name == "topic_known")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("topic_known() reads known dialogue topics, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count != 1)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "topic_known()");
            return ExprType.Boolean;
        }

        if (function.Name is "tile_at" or "tile_name_at" or "object_at" or "object_kind_at")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException($"{function.Name}() reads grid cells, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is not (2 or 3))
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Number, call.Arguments[0].Column, $"{function.Name}()");
            Expect(Check(call.Arguments[1]), ExprType.Number, call.Arguments[1].Column, $"{function.Name}()");
            if (call.Arguments.Count == 3)
            {
                Expect(Check(call.Arguments[2]), ExprType.Text, call.Arguments[2].Column, $"{function.Name}()");
            }

            return ExprType.Text;
        }

        if (function.Name is "object_has_tag" or "object_state")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException($"{function.Name}() reads board objects, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is not (2 or 3))
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, $"{function.Name}()");
            Expect(Check(call.Arguments[1]), ExprType.Text, call.Arguments[1].Column, $"{function.Name}()");
            if (call.Arguments.Count == 3)
            {
                Expect(Check(call.Arguments[2]), ExprType.Text, call.Arguments[2].Column, $"{function.Name}()");
            }

            return function.Name == "object_has_tag" ? ExprType.Boolean : ExprType.Text;
        }

        if (function.Name == "actor_has_tag")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("actor_has_tag() reads area actors, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is not (2 or 3))
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "actor_has_tag()");
            Expect(Check(call.Arguments[1]), ExprType.Text, call.Arguments[1].Column, "actor_has_tag()");
            if (call.Arguments.Count == 3)
            {
                Expect(Check(call.Arguments[2]), ExprType.Text, call.Arguments[2].Column, "actor_has_tag()");
            }

            return ExprType.Boolean;
        }

        if (function.Name == "attached_count")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("attached_count() reads carried board objects, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count != 0)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            return ExprType.Number;
        }

        if (function.Name == "is_attached")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("is_attached() reads carried board objects, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count != 1)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "is_attached()");
            return ExprType.Boolean;
        }

        if (function.Name == "has_group")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("has_group() reads board groups, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is not (2 or 3))
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "has_group()");
            Expect(Check(call.Arguments[1]), ExprType.Number, call.Arguments[1].Column, "has_group()");
            if (call.Arguments.Count == 3)
            {
                Expect(Check(call.Arguments[2]), ExprType.Text, call.Arguments[2].Column, "has_group()");
            }

            return ExprType.Boolean;
        }

        if (function.Name == "group_count")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("group_count() reads board groups, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is < 1 or > 3)
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "group_count()");
            if (call.Arguments.Count >= 2)
            {
                Expect(Check(call.Arguments[1]), ExprType.Number, call.Arguments[1].Column, "group_count()");
            }

            if (call.Arguments.Count == 3)
            {
                Expect(Check(call.Arguments[2]), ExprType.Text, call.Arguments[2].Column, "group_count()");
            }

            return ExprType.Number;
        }

        if (function.Name == "largest_group")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("largest_group() reads board groups, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is not (1 or 2))
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "largest_group()");
            if (call.Arguments.Count == 2)
            {
                Expect(Check(call.Arguments[1]), ExprType.Text, call.Arguments[1].Column, "largest_group()");
            }

            return ExprType.Number;
        }

        if (function.Name == "actor_behavior_state")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException("actor_behavior_state() reads actor state, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is not (1 or 2))
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, "actor_behavior_state()");
            if (call.Arguments.Count == 2)
            {
                Expect(Check(call.Arguments[1]), ExprType.Text, call.Arguments[1].Column, "actor_behavior_state()");
            }

            return ExprType.Text;
        }

        if (function.Name is "tile_at_dir" or "tile_name_at_dir")
        {
            if (!roots.HasFlag(Roots.Campaign))
            {
                throw new ExpressionException($"{function.Name}() reads tilemap cells, but this field isn't a campaign expression.", call.Column);
            }

            if (call.Arguments.Count is not (1 or 2))
            {
                throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
            }

            Expect(Check(call.Arguments[0]), ExprType.Text, call.Arguments[0].Column, $"{function.Name}()");
            if (call.Arguments.Count == 2)
            {
                Expect(Check(call.Arguments[1]), ExprType.Number, call.Arguments[1].Column, $"{function.Name}()");
            }

            return ExprType.Text;
        }

        if (function.Name == "spell_slots" && !roots.HasFlag(Roots.Self))
        {
            throw new ExpressionException("spell_slots() reads self's classes, but this field can't read self.", call.Column);
        }

        if (call.Arguments.Count < function.MinArguments || call.Arguments.Count > function.MaxArguments)
        {
            throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
        }

        foreach (Expr argument in call.Arguments)
        {
            Expect(Check(argument), ExprType.Number, argument.Column, $"{function.Name}()");
        }

        return ExprType.Number;
    }

    /// <summary>class_min and the like: the argument is checked as if inside a class, reading class.id and class.level.</summary>
    private ExprType CheckEachClass(CallExpr call, ExpressionFunction function)
    {
        if (call.Arguments.Count != 1)
        {
            throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
        }

        if (!roots.HasFlag(Roots.Self))
        {
            throw new ExpressionException($"{function.Name}() goes over self's classes, but this field can't read self.", call.Column);
        }

        ExpressionChecker inner = new(rules, module, roots | Roots.Class, useParameters, conditionValues, derivedType, isInferring, _behaviorParameters, _genNames);
        Expect(inner.Check(call.Arguments[0]), ExprType.Number, call.Arguments[0].Column, $"{function.Name}()");
        foreach ((Expr expr, CompiledTable table) in inner.Tables)
        {
            Tables[expr] = table;
        }

        return ExprType.Number;
    }

    /// <summary>Item counters check a boolean for each item, reading item.id and the like.</summary>
    private ExprType CheckEquipped(CallExpr call, ExpressionFunction function)
    {
        if (call.Arguments.Count != 1)
        {
            throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
        }

        Roots needed = function.Name is "equipped" or "equipped_sum" ? Roots.Self : Roots.Campaign;
        if (!roots.HasFlag(needed))
        {
            throw new ExpressionException(function.Name is "equipped" or "equipped_sum"
                ? $"{function.Name}() goes over self's equipment, but this field can't read self."
                : "carried() reads the party's items, but this field isn't a campaign expression.", call.Column);
        }

        ExpressionChecker inner = new(rules, module, roots | Roots.Item, useParameters, conditionValues, derivedType, isInferring, _behaviorParameters, _genNames);
        ExprType expected = function.Name == "equipped_sum" ? ExprType.Number : ExprType.Boolean;
        Expect(inner.Check(call.Arguments[0]), expected, call.Arguments[0].Column, $"{function.Name}()");
        foreach ((Expr expr, CompiledTable table) in inner.Tables)
        {
            Tables[expr] = table;
        }

        return ExprType.Number;
    }

    /// <summary>Party member counters check a boolean for each active party member, reading each as self.</summary>
    private ExprType CheckPartyCount(CallExpr call, ExpressionFunction function)
    {
        if (call.Arguments.Count != 1)
        {
            throw new ExpressionException($"{function.Signature} takes {function.ArgumentCountText}, but got {call.Arguments.Count}.", call.Column);
        }

        if (!roots.HasFlag(Roots.Campaign))
        {
            throw new ExpressionException("party_count() reads the active campaign party, but this field isn't a campaign expression.", call.Column);
        }

        ExpressionChecker inner = new(rules, module, roots | Roots.Self, useParameters, conditionValues, derivedType, isInferring, _behaviorParameters, _genNames);
        Expect(inner.Check(call.Arguments[0]), ExprType.Boolean, call.Arguments[0].Column, $"{function.Name}()");
        foreach ((Expr expr, CompiledTable table) in inner.Tables)
        {
            Tables[expr] = table;
        }

        return ExprType.Number;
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
