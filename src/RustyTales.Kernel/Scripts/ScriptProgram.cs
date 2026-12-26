using System.Globalization;
using Acornima;
using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Descriptors;
using Jint.Runtime.Interop;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Kernel.Scripts;

/// <summary>One compiled script file of a module: its path in the module and its JavaScript.</summary>
public sealed record ScriptFile(string Path, string JavaScript);

/// <summary>
/// A module's compiled scripts, parsed once when the module loads. Scripts with
/// pure top-level declarations (only functions, unmutated literal constants, and
/// handler registrations) can safely reuse a frozen engine with reset constraints
/// across calls; any other script runs in a fresh engine (<see cref="Open"/>), so
/// a script keeps nothing between calls and what it remembers lives in its
/// declared state section.
/// </summary>
public sealed class ScriptProgram
{
    /// <summary>The statements one call may run, counting the scripts' own top level. A deterministic bound, unlike a timeout.</summary>
    public const int StatementBudget = 100_000;

    /// <summary>How deep script functions may call each other.</summary>
    public const int RecursionLimit = 64;

    private static readonly HashSet<string> RegistrationCalls = new(StringComparer.Ordinal)
    {
        "hook", "on", "onEvent", "command", "extendCommand", "extendQuery",
        "timer", "project", "behavior", "exportQuery", "exportAction", "simulation",
    };

    private static readonly HashSet<string> MutatingMethods = new(StringComparer.Ordinal)
    {
        "push", "pop", "shift", "unshift", "splice", "sort", "reverse", "fill", "copyWithin",
        "set", "delete", "clear", "add",
    };

    private static readonly HashSet<string> ObjectMutators = new(StringComparer.Ordinal)
    {
        "assign", "defineProperty", "defineProperties", "setPrototypeOf", "deleteProperty",
    };

    private readonly List<(string Path, Prepared<Script> Script)> _scripts;

    private ScriptProgram(string module, List<(string Path, Prepared<Script> Script)> scripts, bool isPureTopLevel, IReadOnlyList<string> pureConstNames)
    {
        Module = module;
        _scripts = scripts;
        IsPureTopLevel = isPureTopLevel;
        PureConstNames = pureConstNames;
    }

    public string Module { get; }

    /// <summary>
    /// Whether every top-level statement across this module's scripts is a pure function declaration,
    /// an unmutated constant literal binding, or a handler registration, with no prototype or global mutations.
    /// </summary>
    public bool IsPureTopLevel { get; }

    /// <summary>Names of non-primitive top-level <c>const</c> bindings to deep-freeze before reusing an engine.</summary>
    public IReadOnlyList<string> PureConstNames { get; }

    public IEnumerable<string> Paths => _scripts.Select(script => script.Path);

    /// <summary>The text the scripts hold, for a tool that asks which definitions they name.</summary>
    public ScriptTexts Texts() => new(_scripts.Select(script => (Node)script.Script.Program!));

    /// <summary>Parses each file; a syntax error is a problem naming the file, line and column, and leaves no program.</summary>
    public static ScriptProgram? Prepare(string module, string location, IReadOnlyList<ScriptFile> files, List<ModuleDiagnostic> problems)
    {
        int before = problems.Count;
        List<(string, Prepared<Script>)> scripts = [];
        foreach (ScriptFile file in files)
        {
            try
            {
                scripts.Add((file.Path, Engine.PrepareScript(file.JavaScript, file.Path, strict: true)));
            }
            catch (ParseErrorException error)
            {
                problems.Add(new ModuleDiagnostic("script.syntax", $"{file.Path}({error.LineNumber},{error.Column}): {error.Description}. Run `tales module validate` to compile the script again.", module, location, file.Path));
            }
            catch (ScriptPreparationException error)
            {
                string detail = error.InnerException is ParseErrorException parse
                    ? $"{file.Path}({parse.LineNumber},{parse.Column}): {parse.Description}"
                    : $"{file.Path}: {error.Message}";
                problems.Add(new ModuleDiagnostic("script.syntax", $"{detail}. Run `tales module validate` to compile the script again.", module, location, file.Path));
            }
        }

        if (problems.Count > before)
        {
            return null;
        }

        bool isPure = AnalyzeTopLevelPurity(scripts, out List<string> pureConsts);
        return new ScriptProgram(module, scripts, isPure, pureConsts);
    }

    /// <summary>
    /// A fresh engine for one call: strict, with the statement budget,
    /// recursion limit, invariant culture, UTC time zone, and without
    /// <c>Date</c>, <c>Temporal</c>, <c>Intl</c> or <c>Math.random</c>, so a
    /// script can't read the wall clock, host locale or ambient randomness.
    /// The caller installs its host functions, then runs <see cref="Run"/>.
    /// </summary>
    public static Engine Open()
    {
        Engine engine = new(options => options
            .Strict()
            .Culture(CultureInfo.InvariantCulture)
            .LocalTimeZone(TimeZoneInfo.Utc)
            .MaxStatements(StatementBudget)
            .LimitRecursion(RecursionLimit)
            .DisableStringCompilation());
        engine.Global.RemoveOwnProperty("Date");
        engine.Global.RemoveOwnProperty("Temporal");
        engine.Global.RemoveOwnProperty("Intl");
        engine.Global.Get("Math").AsObject().RemoveOwnProperty("random");
        SliceFrozenArrays(engine);
        return engine;
    }

    /// <summary>
    /// Jint 4.18.2's <c>slice</c> returns wrong elements when a frozen array
    /// is cut anywhere but at its start, and every list a script is handed is
    /// frozen. This one cuts a copy.
    /// </summary>
    private static void SliceFrozenArrays(Engine engine)
    {
        ObjectInstance prototype = engine.Intrinsics.Array.PrototypeObject;
        JsValue slice = prototype.Get("slice");
        ClrFunction fixedSlice = new(engine, "slice", (self, arguments) =>
        {
            JsValue from = self is JsArray { Extensible: false } frozen ? new JsArray(engine, [.. frozen]) : self;
            return engine.Call(slice, from, arguments);
        }, 2);
        prototype.FastSetProperty("slice", new PropertyDescriptor(fixedSlice, writable: true, enumerable: false, configurable: true));
    }

    /// <summary>Runs the module's scripts' top level in <paramref name="engine"/>, which registers their handlers.</summary>
    public void Run(Engine engine)
    {
        foreach ((string _, Prepared<Script> script) in _scripts)
        {
            Prepared<Script> prepared = script;
            engine.Execute(in prepared);
        }
    }

    /// <summary>
    /// Deep-freezes top-level constant bindings, built-in prototypes, and <c>globalThis</c>
    /// so a pure-top-level module's engine cannot retain mutable state across pooled calls.
    /// </summary>
    public static void FreezeForReuse(Engine engine, IReadOnlyList<string> constNames)
    {
        JsValue freezeFn = engine.Global.Get("Object").AsObject().Get("freeze");
        HashSet<ObjectInstance> visited = new(ReferenceEqualityComparer.Instance);

        void DeepFreeze(JsValue value)
        {
            if (!value.IsObject())
            {
                return;
            }

            ObjectInstance obj = value.AsObject();
            if (!visited.Add(obj))
            {
                return;
            }

            foreach (JsValue key in obj.GetOwnPropertyKeys(Types.String))
            {
                PropertyDescriptor desc = obj.GetOwnProperty(key);
                if (desc != PropertyDescriptor.Undefined && desc.IsDataDescriptor())
                {
                    DeepFreeze(desc.Value);
                }
            }

            engine.Call(freezeFn, JsValue.Undefined, [obj]);
        }

        foreach (string name in constNames)
        {
            try
            {
                JsValue val = engine.GetValue(name);
                if (val.IsObject())
                {
                    DeepFreeze(val);
                }
            }
            catch
            {
                // Lexical binding may be block/module scoped; ignore if not directly readable.
            }
        }

        string[] builtins = ["Object", "Array", "String", "Number", "Boolean", "Function", "RegExp", "Math", "JSON", "Map", "Set", "Error", "TypeError", "RangeError"];
        foreach (string name in builtins)
        {
            JsValue val = engine.Global.Get(name);
            if (val.IsObject())
            {
                ObjectInstance obj = val.AsObject();
                JsValue proto = obj.Get("prototype");
                if (proto.IsObject())
                {
                    engine.Call(freezeFn, JsValue.Undefined, [proto]);
                }

                engine.Call(freezeFn, JsValue.Undefined, [obj]);
            }
        }

        engine.Call(freezeFn, JsValue.Undefined, [engine.Global]);
    }

    private static bool AnalyzeTopLevelPurity(List<(string Path, Prepared<Script> Script)> scripts, out List<string> nonPrimitiveConsts)
    {
        nonPrimitiveConsts = [];
        if (scripts.Count == 0)
        {
            return false;
        }

        HashSet<string> allConsts = new(StringComparer.Ordinal);
        HashSet<string> mutableContainers = new(StringComparer.Ordinal);
        // Pre-collect hoisted top-level function declarations so registration calls may reference them by name.
        foreach ((string _, Prepared<Script> prepared) in scripts)
        {
            if (prepared.Program is not Script program)
            {
                return false;
            }

            foreach (Statement stmt in program.Body)
            {
                if (stmt is FunctionDeclaration { Id: Identifier fnId })
                {
                    allConsts.Add(fnId.Name);
                }
            }
        }

        foreach ((string _, Prepared<Script> prepared) in scripts)
        {
            if (prepared.Program is not Script program)
            {
                return false;
            }

            foreach (Statement stmt in program.Body)
            {
                if (stmt is FunctionDeclaration)
                {
                    continue;
                }

                if (stmt is VariableDeclaration varDecl)
                {
                    if (varDecl.Kind != VariableDeclarationKind.Const)
                    {
                        return false;
                    }

                    foreach (VariableDeclarator decl in varDecl.Declarations)
                    {
                        if (decl.Id is not Identifier id || decl.Init is null)
                        {
                            return false;
                        }

                        if (!IsPureConstantInit(decl.Init, allConsts, out bool isObjectLike))
                        {
                            return false;
                        }

                        allConsts.Add(id.Name);
                        if (isObjectLike)
                        {
                            mutableContainers.Add(id.Name);
                            nonPrimitiveConsts.Add(id.Name);
                        }
                    }

                    continue;
                }

                if (stmt is ExpressionStatement exprStmt)
                {
                    if (exprStmt.Expression is StringLiteral { Value: "use strict" })
                    {
                        continue;
                    }

                    if (exprStmt.Expression is CallExpression { Callee: Identifier callee } regCall && RegistrationCalls.Contains(callee.Name))
                    {
                        foreach (Node arg in regCall.Arguments)
                        {
                            if (arg is not Expression argExpr || !IsPureConstantInit(argExpr, allConsts, out _))
                            {
                                return false;
                            }
                        }

                        continue;
                    }

                    return false;
                }

                return false;
            }
        }

        // Second pass: walk the full AST of every script to ensure no global/prototype/top-level-const mutation occurs.
        foreach ((string _, Prepared<Script> prepared) in scripts)
        {
            if (prepared.Program is not Script program || HasUnsafeMutation(program, mutableContainers))
            {
                nonPrimitiveConsts.Clear();
                return false;
            }
        }

        return true;
    }

    private static bool IsPureConstantInit(Expression expr, HashSet<string> knownConsts, out bool isObjectLike)
    {
        isObjectLike = false;
        switch (expr)
        {
            case RegExpLiteral reg:
                return reg.RegExp.Flags is not string flags || (!flags.Contains('g') && !flags.Contains('y'));
            case Literal:
                return true;
            case TemplateLiteral tpl:
                return tpl.Expressions.Count == 0;
            case Identifier id:
                isObjectLike = true;
                return knownConsts.Contains(id.Name);
            case UnaryExpression unary when unary.Operator is Operator.UnaryNegation or Operator.UnaryPlus or Operator.LogicalNot or Operator.BitwiseNot:
                return IsPureConstantInit(unary.Argument, knownConsts, out _);
            case FunctionExpression or ArrowFunctionExpression:
                return true;
            case ArrayExpression arr:
                isObjectLike = true;
                foreach (Expression? elem in arr.Elements)
                {
                    if (elem is not null && !IsPureConstantInit(elem, knownConsts, out _))
                    {
                        return false;
                    }
                }

                return true;
            case ObjectExpression obj:
                isObjectLike = true;
                foreach (Node propNode in obj.Properties)
                {
                    if (propNode is not ObjectProperty { Computed: false, Kind: PropertyKind.Init, Value: Expression val }
                        || !IsPureConstantInit(val, knownConsts, out _))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return false;
        }
    }

    private static bool HasUnsafeMutation(Node node, HashSet<string> topConstContainers)
    {
        switch (node)
        {
            case Identifier { Name: "globalThis" or "eval" }:
                return true;
            case MemberExpression { Computed: false, Property: Identifier { Name: "prototype" or "__proto__" } }:
                return true;
            case AssignmentExpression assign when TouchesContainer(assign.Left, topConstContainers):
                return true;
            case UpdateExpression update when TouchesContainer(update.Argument, topConstContainers):
                return true;
            case UnaryExpression { Operator: Operator.Delete } del when TouchesContainer(del.Argument, topConstContainers):
                return true;
            case CallExpression call:
                if (call.Callee is MemberExpression { Computed: false, Property: Identifier method })
                {
                    if (MutatingMethods.Contains(method.Name) && TouchesContainer(call.Callee is MemberExpression m ? m.Object : null, topConstContainers))
                    {
                        return true;
                    }

                    if (ObjectMutators.Contains(method.Name)
                        && call.Arguments.Count > 0
                        && TouchesContainer(call.Arguments[0], topConstContainers))
                    {
                        return true;
                    }
                }

                break;
        }

        foreach (Node child in node.ChildNodes)
        {
            if (HasUnsafeMutation(child, topConstContainers))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TouchesContainer(Node? target, HashSet<string> topConstContainers)
    {
        if (topConstContainers.Count == 0 || target is null)
        {
            return false;
        }

        Node current = target;
        while (current is MemberExpression member)
        {
            current = member.Object;
        }

        return current is Identifier id && topConstContainers.Contains(id.Name);
    }

    /// <summary>
    /// A script failure a host reports instead of letting it escape: a thrown
    /// error, a call past the budget or the recursion limit, or a value of the
    /// wrong type. Null when <paramref name="error"/> is none of them.
    /// </summary>
    public static string? Describe(Exception error)
    {
        return error switch
        {
            JavaScriptException thrown => $"the script threw {thrown.Error}{Where(thrown.Location)}",
            StatementsCountOverflowException => $"the script ran more than {StatementBudget} statements in one call",
            RecursionDepthOverflowException => $"the script called itself deeper than {RecursionLimit}",
            ScriptValueException wrong => wrong.Message,
            JintException other => $"the script failed: {other.Message}",
            _ => null,
        };
    }

    private static string Where(SourceLocation location) =>
        location.SourceFile is null ? "" : $" at {location.SourceFile}({location.Start.Line},{location.Start.Column + 1})";
}

/// <summary>A value crossing between a script and the host had the wrong type.</summary>
public sealed class ScriptValueException(string message) : Exception(message);

/// <summary>
/// The rules values cross the script boundary by. Numbers are decimals in the
/// host and IEEE-754 doubles in a script: a decimal becomes the nearest
/// double, and a double comes back rounded to six decimal places, halves to
/// even, so a script's float noise (0.1 + 0.2) doesn't reach saves. A script
/// number that isn't finite is an error.
/// </summary>
public static class ScriptValues
{
    public const int Decimals = 6;

    public static JsValue ToScript(Value value)
    {
        return value.Type switch
        {
            ExprType.Number => JsNumber.Create((double)value.Number),
            ExprType.Boolean => value.Boolean ? JsBoolean.True : JsBoolean.False,
            _ => new JsString(value.Text),
        };
    }

    /// <summary>The host value of <paramref name="value"/> as <paramref name="type"/>; <paramref name="what"/> names it in the error.</summary>
    /// <exception cref="ScriptValueException">The value isn't a <paramref name="type"/>.</exception>
    public static Value FromScript(JsValue value, ExprType type, string what)
    {
        switch (type)
        {
            case ExprType.Number when value.IsNumber():
                return Value.Of(Number(value.AsNumber(), what));
            case ExprType.Boolean when value.IsBoolean():
                return Value.Of(value.AsBoolean());
            case ExprType.Text when value.IsString():
                return Value.Of(value.AsString());
            default:
                throw new ScriptValueException($"{what} must be a {TypeName(type)}, but the script gave {Describe(value)}");
        }
    }

    /// <summary>The host value of a script value whose type isn't fixed: a number, boolean or string.</summary>
    public static Value? FromAny(JsValue value)
    {
        if (value.IsNumber() && double.IsFinite(value.AsNumber()) && Math.Abs(value.AsNumber()) <= 7.9e27)
        {
            return Value.Of(Number(value.AsNumber(), "a number"));
        }

        if (value.IsBoolean())
        {
            return Value.Of(value.AsBoolean());
        }

        return value.IsString() ? Value.Of(value.AsString()) : null;
    }

    public static decimal Number(double number, string what)
    {
        if (!double.IsFinite(number) || Math.Abs(number) > 7.9e27)
        {
            throw new ScriptValueException($"{what} must be a finite number, but the script gave {number}");
        }

        return Math.Round((decimal)number, Decimals, MidpointRounding.ToEven);
    }

    /// <summary>The TypeScript name of <paramref name="type"/>.</summary>
    public static string TypeName(ExprType type) => type switch
    {
        ExprType.Number => "number",
        ExprType.Boolean => "boolean",
        _ => "string",
    };

    private static string Describe(JsValue value)
    {
        if (value.IsUndefined())
        {
            return "undefined";
        }

        if (value.IsNull())
        {
            return "null";
        }

        return value.IsString() ? $"the string \"{value.AsString()}\"" : $"{value.Type.ToString().ToLowerInvariant()} {value}";
    }
}
