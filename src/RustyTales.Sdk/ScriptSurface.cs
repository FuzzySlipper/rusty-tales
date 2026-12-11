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

/// <summary>A typed field of a hook's input or an event: <c>firearm</c>, a text.</summary>
/// <param name="Of">For a text naming a definition (module:id), that definition's type: scripts then see it typed as the loaded IDs of that type, so an undeclared ID is a type error.</param>
public sealed record ScriptField(string Name, ExprType Type, string Description, string? Of = null);

/// <summary>
/// A named moment a domain announces, which scripts may handle with
/// <c>on("vault.deposited", e =&gt; ...)</c>. The domain raises it with
/// <see cref="DomainContext.Raise"/>; every module's handler runs, in load order.
/// </summary>
public sealed record ScriptEvent(string Name, string Description, IReadOnlyList<ScriptField> Fields);

/// <summary>
/// A decision a domain lets a module make: the domain asks with
/// <see cref="DomainContext.Decide"/> and uses its own C# rule when no loaded
/// module's script answers (<c>hook("volley.misfires", input =&gt; ...)</c>). At
/// most one module answers a hook. Hooks run when the domain asks (on a
/// command, an event or its own decision cadence), never on every clock step
/// by themselves. A script that returns <c>undefined</c> gives no answer, and
/// the domain keeps its own rule for that call.
/// </summary>
/// <param name="Query">
/// A query hook is asked while the domain only looks, such as an AI choosing
/// what to propose, which an observer may ask again: its handler reads its
/// state and input but may not set, schedule, say, ask for operations or roll.
/// </param>
public sealed record ScriptHook(string Name, string Description, IReadOnlyList<ScriptField> Input, ExprType Returns, bool Query = false);
