using System.Reflection;

namespace RustyTales.Tests;

/// <summary>Stands for an Engine service: asks a test first, and passes on what it doesn't answer.</summary>
internal class Relay : DispatchProxy
{
    private object _target = null!;
    private Func<MethodInfo, object?[], object?> _ask = null!;

    public static T Of<T>(T target, Func<MethodInfo, object?[], object?> ask)
        where T : class
    {
        T proxy = Create<T, Relay>();
        Relay relay = (Relay)(object)proxy;
        relay._target = target;
        relay._ask = ask;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? arguments) =>
        _ask(method!, arguments ?? []) ?? method!.Invoke(_target, BindingFlags.DoNotWrapExceptions, null, arguments, null);
}
