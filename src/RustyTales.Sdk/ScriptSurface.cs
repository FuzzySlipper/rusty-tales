using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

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
/// An operation a domain exposes to data and scripts: its shape (the fields an
/// <c>{ "op": name, ... }</c> takes) and what it does.
/// </summary>
public sealed record ScriptOperation(DefinitionType Shape, Action<DomainContext, JsonElement> Apply);

/// <summary>A typed field of a hook point's query or an event point, as a script sees it: <c>firearm</c>, a text.</summary>
/// <param name="Of">For a text naming a definition (module:id), that definition's type: scripts then see it typed as the loaded IDs of that type, so an undeclared ID is a type error.</param>
/// <param name="List">Whether the field is a list of <paramref name="Type"/> (read-only in the script).</param>
public sealed record ScriptField(string Name, ExprType Type, string Description, string? Of = null, bool List = false);

/// <summary>A value a script reads in a hook point's query or an event: one value, or a list for a <see cref="ScriptField"/> with <c>List</c>.</summary>
public readonly record struct ScriptArg(Value? One, IReadOnlyList<Value>? Many)
{
    public static implicit operator ScriptArg(Value value) => new(value, null);

    public static ScriptArg Of(decimal number) => Value.Of(number);

    public static ScriptArg Of(bool boolean) => Value.Of(boolean);

    public static ScriptArg Of(string text) => Value.Of(text);

    public static ScriptArg List(IEnumerable<string> texts) => new(null, texts.Select(Value.Of).ToList());
}
