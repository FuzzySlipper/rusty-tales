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
/// A module's compiled scripts, parsed once when the module loads. Every call
/// runs them in a fresh engine (<see cref="Open"/>), so a script keeps nothing
/// between calls: what it remembers lives in its declared state section.
/// </summary>
public sealed class ScriptProgram
{
    /// <summary>The statements one call may run, counting the scripts' own top level. A deterministic bound, unlike a timeout.</summary>
    public const int StatementBudget = 100_000;

    /// <summary>How deep script functions may call each other.</summary>
    public const int RecursionLimit = 64;

    private readonly List<(string Path, Prepared<Script> Script)> _scripts;

    private ScriptProgram(string module, List<(string Path, Prepared<Script> Script)> scripts)
    {
        Module = module;
        _scripts = scripts;
    }

    public string Module { get; }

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

        return problems.Count > before ? null : new ScriptProgram(module, scripts);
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
