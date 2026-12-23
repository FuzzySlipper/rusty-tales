using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Sdk;

/// <summary>
/// A root a domain exposes to expressions and scripts, read as
/// <c>&lt;root&gt;.&lt;member&gt;</c>: <c>vault.balance.gold</c>. <paramref name="Read"/>
/// returns null for a member the root doesn't have.
/// </summary>
public sealed record ScriptRoot(string Name, string Description, IReadOnlyList<string> Members, Func<DomainContext, string, Value?> Read);

/// <summary>A pure function a domain exposes: typed arguments in, a typed value out, no state.</summary>
public sealed record ScriptFunction(string Name, string Description, IReadOnlyList<ExprType> Parameters, ExprType Returns, Func<IReadOnlyList<Value>, Value> Call);

/// <summary>
/// A read-only query function a domain exposes to scripts: typed arguments in,
/// a frozen structured value (record, list of records, or scalar/null) out,
/// reading live game state deterministically through <see cref="DomainContext"/>.
/// Safe inside read-only hooks, events, timers, and commands.
/// </summary>
public sealed record ScriptQuery(
    string Name,
    string Description,
    IReadOnlyList<(string Name, ExprType Type)> Parameters,
    ScriptField Returns,
    Func<DomainContext, IReadOnlyList<Value>, ScriptArg> Call,
    int OptionalCount = 0,
    IReadOnlySet<int>? AnyScalarParameters = null);

/// <summary>
/// A read-only query in a namespace, called as <c>&lt;namespace&gt;.&lt;name&gt;(...)</c> (<c>world.cell(x, y)</c>),
/// whose arguments are schema-typed values such as points (<c>[x, y]</c>) and option records,
/// checked where they enter the call; with no <paramref name="Namespace"/> it is called by its name alone. Its answer is typed and frozen like a <see cref="ScriptQuery"/>'s.
/// A trailing <paramref name="OptionalCount"/> arguments may be left out and reach
/// <paramref name="Call"/> as JSON null. <paramref name="Example"/> is a line of TypeScript using it.
/// </summary>
public sealed record ScriptNamespaceQuery(
    string Namespace,
    string Name,
    string Description,
    string Example,
    IReadOnlyList<ScriptRecordField> Parameters,
    ScriptField Returns,
    Func<DomainContext, IReadOnlyList<JsonElement>, ScriptArg> Call,
    int OptionalCount = 0)
{
    public string QualifiedName => Namespace.Length == 0 ? Name : $"{Namespace}.{Name}";
}

/// <summary>
/// An operation a domain exposes to data and scripts: its shape (the fields an
/// <c>{ "op": name, ... }</c> takes) and what it does.
/// </summary>
/// <param name="WaitsForOthers">
/// Whether a group whose wake asks for this should first hear what the others due at that moment do
/// (<see cref="GroupWake.WaitsForOthers"/>), or null when it never needs to.
/// </param>
public sealed record ScriptOperation(DefinitionType Shape, Action<DomainContext, JsonElement> Apply, Func<GroupWake, JsonElement, bool>? WaitsForOthers = null);

/// <summary>A typed field of a hook point's query or an event point, as a script sees it: <c>firearm</c>, a text.</summary>
/// <param name="Type">The value's type; ignored for a <paramref name="Record"/>, <paramref name="Schema"/>, or <paramref name="CharacterHandle"/> field.</param>
/// <param name="Of">For a text naming a definition (module:id), that definition's type: scripts then see it typed as the loaded IDs of that type, so an undeclared ID is a type error.</param>
/// <param name="List">Whether the field is a list of <paramref name="Type"/>, <paramref name="Record"/>s, or <c>CharacterHandle</c>s (read-only in the script).</param>
/// <param name="Record">For a field that is a record (or, with <paramref name="List"/>, a list of records): its shape, a named TypeScript interface.</param>
/// <param name="Nullable">Whether the field or return value may be null.</param>
/// <param name="Schema">For a field carrying a structured <see cref="ScriptSchemaType"/> value directly (deep-frozen in scripts, typed in <c>tales.d.ts</c>).</param>
/// <param name="CharacterHandle">Whether the field passes a live <c>CharacterHandle</c> (or with <paramref name="List"/>, a list of them).</param>
public sealed record ScriptField(
    string Name,
    ExprType Type,
    string Description,
    string? Of = null,
    bool List = false,
    ScriptRecord? Record = null,
    bool Nullable = false,
    bool Scalar = false,
    bool Map = false,
    ScriptSchemaType? Schema = null,
    bool CharacterHandle = false)
{
    /// <summary>A field holding one <paramref name="record"/>, or with <paramref name="list"/> a list of them.</summary>
    public static ScriptField RecordOf(string name, ScriptRecord record, string description, bool list = false, bool nullable = false) =>
        new(name, ExprType.Text, description, List: list, Record: record, Nullable: nullable);

    /// <summary>A read-only key-value map of scalar values (<c>Readonly&lt;Record&lt;string, number | boolean | string&gt;&gt;</c>).</summary>
    public static ScriptField ScalarMap(string name, string description) =>
        new(name, ExprType.Text, description, Scalar: true, Map: true);

    /// <summary>A field holding a typed <see cref="ScriptSchemaType"/> structured value.</summary>
    public static ScriptField SchemaOf(string name, ScriptSchemaType schema, string description) =>
        new(name, ExprType.Text, description, Nullable: schema.Nullable, Schema: schema);

    /// <summary>A field holding a live <c>CharacterHandle</c> (or list of them).</summary>
    public static ScriptField CharacterOf(string name, string description, bool list = false, bool nullable = false) =>
        new(name, ExprType.Text, description, List: list, Nullable: nullable, CharacterHandle: true);
}

/// <summary>
/// The shape of a record a script reads in a query or an event: named, typed fields (which
/// may be records or lists themselves), declared like the rest and seen by scripts as the
/// read-only TypeScript interface <paramref name="Name"/>. Two domains may share one record
/// only as the same declaration.
/// </summary>
public sealed record ScriptRecord(string Name, string Description, IReadOnlyList<ScriptField> Fields);

/// <summary>
/// A value a script reads in a hook point's query or an event: one value; a list for a
/// <see cref="ScriptField"/> with <c>List</c>; a record's fields; a list of records; a
/// structured JSON value for a <see cref="ScriptSchemaType"/> field; or one/many live
/// character handles. Numbers convert as everywhere else a script reads one.
/// </summary>
public readonly record struct ScriptArg(
    Value? One,
    IReadOnlyList<Value>? Many,
    IReadOnlyList<(string Name, ScriptArg Value)>? RecordFields = null,
    IReadOnlyList<IReadOnlyList<(string Name, ScriptArg Value)>>? RecordList = null,
    JsonElement? JsonValue = null,
    string? CharacterId = null,
    IReadOnlyList<string>? CharacterIds = null)
{
    public static implicit operator ScriptArg(Value value) => new(value, null);

    public static ScriptArg Null => default;

    public static ScriptArg Of(decimal number) => Value.Of(number);

    public static ScriptArg Of(bool boolean) => Value.Of(boolean);

    public static ScriptArg Of(string text) => Value.Of(text);

    public static ScriptArg List(IEnumerable<string> texts) => new(null, texts.Select(Value.Of).ToList());

    public static ScriptArg List(IEnumerable<decimal> numbers) => new(null, numbers.Select(Value.Of).ToList());

    /// <summary>A record: its fields by name, in its <see cref="ScriptRecord"/>'s order.</summary>
    public static ScriptArg Record(params (string Name, ScriptArg Value)[] fields) => new(null, null, fields);

    /// <summary>A list of records, each as <see cref="Record"/> takes its fields.</summary>
    public static ScriptArg Records(IEnumerable<IReadOnlyList<(string Name, ScriptArg Value)>> records) => new(null, null, null, records.ToList());

    /// <summary>A frozen key-value map of scalar values.</summary>
    public static ScriptArg Map(IEnumerable<KeyValuePair<string, Value>> entries) =>
        new(null, null, entries.Select(entry => (entry.Key, (ScriptArg)entry.Value)).ToList());

    /// <summary>A frozen structured JSON value for a <see cref="ScriptSchemaType"/> field.</summary>
    public static ScriptArg Json(JsonElement value) => new(null, null, JsonValue: value);

    /// <summary>A live <c>CharacterHandle</c> for <paramref name="id"/>, or <see cref="Null"/> when empty/null.</summary>
    public static ScriptArg Character(string? id) => string.IsNullOrEmpty(id) ? Null : new(null, null, CharacterId: id);

    /// <summary>A frozen list of live <c>CharacterHandle</c>s for <paramref name="ids"/>.</summary>
    public static ScriptArg Characters(IEnumerable<string> ids) => new(null, null, CharacterIds: ids.ToList());
}
