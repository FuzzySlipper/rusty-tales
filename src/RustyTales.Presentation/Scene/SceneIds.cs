namespace RustyTales.Presentation.Scene;

/// <summary>
/// The Engine IDs one scene publishes under: appearance objects (which
/// animation instances and joint attachments also name), particle emitters,
/// lights and decals each have their own namespace. Every renderer the scene
/// composes takes its IDs from here, so no two renderers can pick the same
/// one. An ID is never handed out twice: a retired object's ID can't be taken
/// by a new object while the Engine may still hold the old one.
/// </summary>
public sealed class SceneIds
{
    public IdPool Objects { get; } = new("object");

    public IdPool Emitters { get; } = new("emitter");

    public IdPool Lights { get; } = new("light");

    public IdPool Decals { get; } = new("decal");
}

/// <summary>One Engine ID namespace, handed out in order from 1.</summary>
public sealed class IdPool(string name)
{
    private ulong _next = 1;

    /// <summary>The next ID, for one object the caller keeps for as long as it shows.</summary>
    public ulong Take() => _next++;

    /// <summary>
    /// <paramref name="size"/> consecutive IDs for a renderer that numbers what
    /// it shows itself (the nth sprite of an area's fx, a ring of short-lived
    /// combat effects), so the same content keeps the same IDs from step to step.
    /// </summary>
    public IdBlock Reserve(ulong size)
    {
        if (size == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), "An ID block holds at least one ID.");
        }

        IdBlock block = new(name, _next, size);
        _next += size;
        return block;
    }
}

/// <summary>Consecutive IDs reserved for one renderer.</summary>
public readonly record struct IdBlock(string Namespace, ulong First, ulong Size)
{
    /// <summary>The <paramref name="index"/>th ID of the block; past its end is a bug in the renderer that reserved it.</summary>
    public ulong this[ulong index] => index < Size
        ? First + index
        : throw new InvalidOperationException($"The renderer reserved {Size} {Namespace} IDs and asked for number {index}; reserve a larger block.");

    /// <summary>The <paramref name="count"/>th ID going round the block, for effects that are long gone before the ring comes back to them.</summary>
    public ulong Cycle(ulong count) => First + (count % Size);

    public bool Contains(ulong id) => id >= First && id - First < Size;

    /// <summary>Checks a renderer that counted its own IDs up from <see cref="First"/> stayed inside the block; <paramref name="next"/> is the ID it would use next.</summary>
    public void CheckUsedTo(ulong next)
    {
        if (next - First > Size)
        {
            throw new InvalidOperationException($"The renderer reserved {Size} {Namespace} IDs and used {next - First}; reserve a larger block.");
        }
    }
}

/// <summary>Hands out a block's IDs from its first on, for content renumbered whenever it is rebuilt.</summary>
public sealed class IdRun(IdBlock block)
{
    private ulong _next;

    public ulong Take() => block[_next++];

    /// <summary>Starts again at the block's first ID.</summary>
    public void Restart() => _next = 0;
}
