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

/// <summary>A named moment a domain announces, which scripts may handle: <c>vault.deposited</c>.</summary>
public sealed record ScriptEvent(string Name, string Description, IReadOnlyList<string> Fields);
