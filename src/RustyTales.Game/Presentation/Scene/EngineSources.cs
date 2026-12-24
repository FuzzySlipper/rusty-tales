using System.Numerics;
using RustyTales.Core.Domains.Flows;
using RustyTales.Sdk;

namespace RustyTales.Presentation.Scene;

/// <summary>What of one kind the Engine was given, by the name play has for it, so that only what differs is given again.</summary>
internal sealed class EngineSources<T>
{
    private readonly Dictionary<string, (T Value, ulong Id)> _has = new(StringComparer.Ordinal);
    private ulong _nextId = 1;

    public void Match(IEnumerable<T> wanted, Func<T, string> nameOf, Action<T, ulong> set, Action<ulong> remove)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (T value in wanted)
        {
            string name = nameOf(value);
            seen.Add(name);
            bool known = _has.TryGetValue(name, out (T Value, ulong Id) was);
            if (known && EqualityComparer<T>.Default.Equals(was.Value, value))
            {
                continue;
            }

            ulong id = known ? was.Id : _nextId++;
            set(value, id);
            _has[name] = (value, id);
        }

        if (seen.Count == _has.Count)
        {
            return;
        }

        foreach (string gone in _has.Keys.Where(name => !seen.Contains(name)).ToList())
        {
            remove(_has[gone].Id);
            _has.Remove(gone);
        }
    }

    /// <summary>The name of what has <paramref name="id"/>, or null.</summary>
    public string? NameOf(ulong id) => _has.FirstOrDefault(entry => entry.Value.Id == id).Key;
}

/// <summary>Places of the world (X east, Y south, Z up) as the Engine has them (X east, Y up, Z south).</summary>
internal static class EnginePlaces
{
    public static Vector3 InEngine(this WorldPoint at) => new((float)at.X, (float)at.Z, (float)at.Y);

    public static Vector3 EngineMiddle(this FlowBox box) => new((float)box.X, (float)box.Z, (float)box.Y);

    public static Vector3 EngineHalf(this FlowBox box) => new Vector3((float)box.Width, (float)box.Height, (float)box.Depth) / 2;
}
