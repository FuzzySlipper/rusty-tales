namespace RustyTales.Sdk;

/// <summary>
/// A decision a domain leaves open for others to make: the domain that owns it
/// registers the point and asks it with a query, and any domain (a built-in
/// one, a baked native module domain, later a script) registers a
/// <see cref="Hook"/> that answers. The owner registers its own data rule as a
/// hook too, so it answers when nothing registered after it does.
/// </summary>
public abstract class HookPoint(string name, string description)
{
    public string Name { get; } = name;

    public string Description { get; } = description;
}

/// <summary>A hook point asked with <typeparamref name="TQuery"/>, answered with <typeparamref name="TAnswer"/> (null: no answer, ask the next hook).</summary>
public sealed class HookPoint<TQuery, TAnswer>(string name, string description) : HookPoint(name, description)
    where TAnswer : class;

/// <summary>One answer to a hook point, registered by a domain.</summary>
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
