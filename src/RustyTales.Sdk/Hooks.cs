using System.Text.Json;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk;

/// <summary>
/// One field of a hook query or event, declaring its script descriptor and getter together once
/// so field names, types, descriptions, and extraction stay in sync.
/// </summary>
public sealed class HookField<T>(ScriptField shape, Func<T, ScriptArg> read)
{
    public ScriptField Shape { get; } = shape;

    public Func<T, ScriptArg> Read { get; } = read;

    public static HookField<T> Text(string name, string description, Func<T, string> read, string? of = null) =>
        new(new ScriptField(name, ExprType.Text, description, of), value => ScriptArg.Of(read(value)));

    public static HookField<T> NullableText(string name, string description, Func<T, string?> read, string? of = null) =>
        new(new ScriptField(name, ExprType.Text, description, of, Nullable: true), value => read(value) is string text ? ScriptArg.Of(text) : ScriptArg.Null);

    public static HookField<T> Number(string name, string description, Func<T, decimal> read) =>
        new(new ScriptField(name, ExprType.Number, description), value => ScriptArg.Of(read(value)));

    public static HookField<T> Boolean(string name, string description, Func<T, bool> read) =>
        new(new ScriptField(name, ExprType.Boolean, description), value => ScriptArg.Of(read(value)));

    public static HookField<T> TextList(string name, string description, Func<T, IReadOnlyList<string>> read, string? of = null) =>
        new(new ScriptField(name, ExprType.Text, description, of, List: true), value => ScriptArg.List(read(value)));

    public static HookField<T> Schema(string name, ScriptSchemaType schema, string description, Func<T, JsonElement> read) =>
        new(ScriptField.SchemaOf(name, schema, description), value => ScriptArg.Json(read(value)));

    public static HookField<T> Record(string name, ScriptRecord record, string description, Func<T, ScriptArg> read, bool list = false, bool nullable = false) =>
        new(ScriptField.RecordOf(name, record, description, list: list, nullable: nullable), read);

    public static HookField<T> ScalarMap(string name, string description, Func<T, IReadOnlyDictionary<string, Value>> read) =>
        new(ScriptField.ScalarMap(name, description), value => ScriptArg.Map(read(value)));

    public static HookField<T> Character(string name, string description, Func<T, string?> read, bool nullable = false) =>
        new(ScriptField.CharacterOf(name, description, list: false, nullable: nullable), value => ScriptArg.Character(read(value)));

    public static HookField<T> Characters(string name, string description, Func<T, IReadOnlyList<string>> read) =>
        new(ScriptField.CharacterOf(name, description, list: true, nullable: false), value => ScriptArg.Characters(read(value)));
}

/// <summary>
/// A decision a domain leaves open for others to make. The domain that owns
/// it declares the point, and asks it with a typed query through
/// <see cref="DomainRegistry.Ask{TQuery, TAnswer}"/>. Every tier answers the
/// same point:
/// a module's script (<c>hook(name, (query, state) =&gt; answer)</c>), then the C#
/// <see cref="Hook"/>s domains registered, the last registered first, ending
/// with the owner's own data rule when it registers one. The first answer
/// decides; a script returning <c>undefined</c> and a C# hook returning null
/// both pass the question on.
/// </summary>
/// <remarks>
/// The point also says how a script sees it: the query's fields, the answer's
/// type (either a scalar <see cref="ExprType"/> or a structured <see cref="ScriptSchemaType"/>),
/// and whether it is read-only. A read-only point is asked while the
/// domain only looks (an AI choosing what to propose, which may be asked
/// again): a script answering it may read its state and the query, but not
/// set, schedule, say, ask for operations or roll. The generated
/// <c>tales.d.ts</c> and <c>tales schema scripts</c> are built from it.
/// </remarks>
public abstract class HookPoint(
    string name,
    string description,
    IReadOnlyList<ScriptField> query,
    ExprType answer,
    bool answerMayBeNull,
    bool readOnly,
    bool nullPasses = false,
    bool falsePasses = false,
    ScriptSchemaType? answerSchema = null)
{
    public string Name { get; } = name;

    public string Description { get; } = description;

    /// <summary>The query's fields, as a script sees them.</summary>
    public IReadOnlyList<ScriptField> Query { get; } = query;

    /// <summary>The answer's scalar type when <see cref="AnswerSchema"/> is null.</summary>
    public ExprType Answer { get; } = answer;

    /// <summary>
    /// The structured schema a script answers with (record, list, map, union, or scalar), validated
    /// uniformly by <see cref="ScriptSchema.FromScript"/>; null for plain scalar hooks that use <see cref="Answer"/>.
    /// </summary>
    public ScriptSchemaType? AnswerSchema { get; } = answerSchema;

    /// <summary>Whether a script may answer null (a real answer: "none"), as well as a value.</summary>
    public bool AnswerMayBeNull { get; } = answerMayBeNull;

    /// <summary>
    /// Whether returning <c>null</c> from a script means "pass / fall back to the next handler or
    /// the domain's built-in rule" (just like <c>undefined</c>), rather than a terminal "none" answer.
    /// When <see langword="true"/>, single-function hooks returning <c>null</c> discard queued effects
    /// and pass without rolling dice, and two-phase <c>{ when, run }</c> hooks must return a non-null
    /// value from <c>run</c> (returning <c>false</c> from <c>when</c> to pass instead).
    /// </summary>
    public bool NullPasses { get; } = nullPasses;

    /// <summary>
    /// Whether returning <c>false</c> from a boolean hook script means "not handled — pass / fall
    /// back to the next handler or the domain's built-in rule" (as on <c>area.object_verb</c>,
    /// <c>spell.field_cast</c>, and <c>board.cell_clicked</c>), rather than a terminal <c>false</c>
    /// outcome (as on <c>shop.theft</c>). When <see langword="true"/>, single-function hooks returning
    /// <c>false</c> discard queued effects and pass without rolling dice, and two-phase
    /// <c>{ when, run }</c> hooks must return <c>true</c> from <c>run</c>.
    /// </summary>
    public bool FalsePasses { get; } = falsePasses;

    /// <summary>Whether a script answering it may only read.</summary>
    public bool ReadOnly { get; } = readOnly;

    /// <summary>
    /// Parses a hook query or answer schema from JSON, resolving local <c>{ "ref": "Name" }</c>
    /// schema references against <paramref name="declaringModule"/>'s declared schemas.
    /// </summary>
    public static ScriptSchemaType? ParseSchema(
        JsonElement schemaJson,
        ModuleManifest? declaringModule,
        string path,
        Action<string, string, string> error,
        string rule = "hook.schema") =>
        ScriptSchema.Parse(schemaJson, path, error, rule, declaringModule?.SchemasOrEmpty);

    /// <summary>The script's scalar answer (null when it answered null) as the point's typed answer.</summary>
    internal abstract object AnswerFromScript(Value? answer);

    /// <summary>The script's schema-validated <see cref="AnswerSchema"/> value (null when it answered null) as the point's typed answer.</summary>
    internal abstract object AnswerFromScript(JsonElement? answer);

    /// <summary>A typed query as the fields a script sees.</summary>
    internal abstract IReadOnlyList<(string Name, ScriptArg Value)> QueryForScript(object query);
}

/// <summary>A hook point asked with <typeparamref name="TQuery"/>, answered with <typeparamref name="TAnswer"/> (null: no answer, ask the next one).</summary>
public sealed class HookPoint<TQuery, TAnswer> : HookPoint
    where TAnswer : class
{
    private readonly Func<TQuery, IReadOnlyList<(string Name, ScriptArg Value)>> _queryForScript;
    private readonly Func<Value?, TAnswer>? _answerFromScalar;
    private readonly Func<JsonElement?, TAnswer>? _answerFromSchema;

    /// <summary>Declares a scalar-answered hook point with each query field declared once alongside its getter.</summary>
    public HookPoint(
        string name,
        string description,
        IReadOnlyList<HookField<TQuery>> fields,
        ExprType answer,
        Func<Value?, TAnswer> answerFromScript,
        bool answerMayBeNull = false,
        bool readOnly = false,
        bool nullPasses = false,
        bool falsePasses = false)
        : base(name, description, fields.Select(f => f.Shape).ToList(), answer, answerMayBeNull, readOnly, nullPasses, falsePasses, answerSchema: null)
    {
        _queryForScript = query => fields.Select(f => (f.Shape.Name, f.Read(query))).ToList();
        _answerFromScalar = answerFromScript;
    }

    /// <summary>Declares a schema-answered hook point with each query field declared once alongside its getter.</summary>
    public HookPoint(
        string name,
        string description,
        IReadOnlyList<HookField<TQuery>> fields,
        ScriptSchemaType answerSchema,
        Func<JsonElement?, TAnswer> answerFromSchema,
        bool answerMayBeNull = false,
        bool readOnly = false,
        bool nullPasses = false,
        bool falsePasses = false)
        : base(name, description, fields.Select(f => f.Shape).ToList(), ExprType.Text, answerMayBeNull, readOnly, nullPasses, falsePasses, answerSchema: answerSchema)
    {
        _queryForScript = query => fields.Select(f => (f.Shape.Name, f.Read(query))).ToList();
        _answerFromSchema = answerFromSchema;
    }

    /// <summary>Declares a scalar-answered hook point with an explicit query descriptor list and mapper.</summary>
    public HookPoint(
        string name,
        string description,
        IReadOnlyList<ScriptField> query,
        Func<TQuery, IReadOnlyList<(string Name, ScriptArg Value)>> queryForScript,
        ExprType answer,
        Func<Value?, TAnswer> answerFromScript,
        bool answerMayBeNull = false,
        bool readOnly = false,
        bool nullPasses = false,
        bool falsePasses = false)
        : base(name, description, query, answer, answerMayBeNull, readOnly, nullPasses, falsePasses, answerSchema: null)
    {
        _queryForScript = queryForScript;
        _answerFromScalar = answerFromScript;
    }

    internal override object AnswerFromScript(Value? answer) => _answerFromScalar!(answer);

    internal override object AnswerFromScript(JsonElement? answer) => _answerFromSchema!(answer);

    internal override IReadOnlyList<(string Name, ScriptArg Value)> QueryForScript(object query) => _queryForScript((TQuery)query);

    /// <summary>The fields a script reads for <paramref name="query"/>, as this point's hooks see it (for a domain passing the same query to attached behaviors).</summary>
    public IReadOnlyList<(string Name, ScriptArg Value)> ScriptFieldsOf(TQuery query) => _queryForScript(query);
}

/// <summary>One C# answer to a hook point, registered by a domain.</summary>
public sealed class Hook
{
    private readonly Func<DomainContext, object, object?> _answer;

    private Hook(HookPoint point, string id, string description, Func<DomainContext, object, object?> answer)
    {
        Point = point;
        Id = id;
        Description = description;
        _answer = answer;
    }

    public HookPoint Point { get; }

    /// <summary>The hook's name, unique among every domain's hooks.</summary>
    public string Id { get; }

    public string Description { get; }

    public static Hook For<TQuery, TAnswer>(HookPoint<TQuery, TAnswer> point, string id, string description, Func<DomainContext, TQuery, TAnswer?> answer)
        where TAnswer : class
        => new(point, id, description, (context, query) => answer(context, (TQuery)query));

    internal object? Answer(DomainContext context, object query) => _answer(context, query);
}

/// <summary>
/// A moment a domain announces, which other domains and scripts handle. The
/// domain declares it and raises it with a typed event through
/// <see cref="DomainRegistry.Raise{TEvent}"/>: every C# <see cref="EventHandler"/>
/// runs, in registration order, then every module's script handler
/// (<c>on(name, (event, state) =&gt; ...)</c>), in load order.
/// </summary>
public abstract class EventPoint(string name, string description, IReadOnlyList<ScriptField> fields)
{
    public string Name { get; } = name;

    public string Description { get; } = description;

    /// <summary>The event's fields, as a script sees them.</summary>
    public IReadOnlyList<ScriptField> Fields { get; } = fields;
}

/// <summary>An event point raised with a <typeparamref name="TEvent"/>.</summary>
public sealed class EventPoint<TEvent> : EventPoint
{
    private readonly Func<TEvent, IReadOnlyList<(string Name, ScriptArg Value)>> _fieldsForScript;

    public EventPoint(string name, string description, IReadOnlyList<ScriptField> fields, Func<TEvent, IReadOnlyList<(string Name, ScriptArg Value)>> fieldsForScript)
        : base(name, description, fields)
    {
        _fieldsForScript = fieldsForScript;
    }

    public EventPoint(string name, string description, IReadOnlyList<HookField<TEvent>> fields)
        : base(name, description, fields.Select(f => f.Shape).ToList())
    {
        _fieldsForScript = raised => fields.Select(f => (f.Shape.Name, f.Read(raised))).ToList();
    }

    internal IReadOnlyList<(string Name, ScriptArg Value)> FieldsForScript(TEvent raised) => _fieldsForScript(raised);
}

/// <summary>One C# handler of an event point, registered by a domain.</summary>
public sealed class EventHandler
{
    private readonly Action<DomainContext, object> _handle;

    private EventHandler(EventPoint point, string id, string description, Action<DomainContext, object> handle)
    {
        Point = point;
        Id = id;
        Description = description;
        _handle = handle;
    }

    public EventPoint Point { get; }

    /// <summary>The handler's name, unique among every domain's handlers.</summary>
    public string Id { get; }

    public string Description { get; }

    public static EventHandler For<TEvent>(EventPoint<TEvent> point, string id, string description, Action<DomainContext, TEvent> handle)
        => new(point, id, description, (context, raised) => handle(context, (TEvent)raised));

    internal void Handle(DomainContext context, object raised) => _handle(context, raised);
}
