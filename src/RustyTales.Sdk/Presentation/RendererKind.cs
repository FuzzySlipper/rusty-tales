namespace RustyTales.Sdk.Presentation;

/// <summary>What a renderer kind draws.</summary>
public enum RendererSubject
{
    /// <summary>An area's world: walls, floors, tiles, terrain, voxels. An area names it in <c>renderer</c>.</summary>
    Area,

    /// <summary>One figure. A figure asset names it in <c>figure.kind</c>.</summary>
    Figure,
}

/// <summary>
/// A renderer kind module data can name. Tales declares its built-in kinds;
/// a native domain declares the kinds it adds, so <c>tales module validate</c>
/// and <c>tales schema</c> know them without the Engine, and registers their
/// renderers in the Game's renderer registry.
/// </summary>
/// <param name="Name">The name data uses, in snake_case.</param>
/// <param name="Subject">Whether it draws areas or figures.</param>
/// <param name="Description">What it draws and from which fields, for <c>tales schema</c>.</param>
public sealed record RendererKind(string Name, RendererSubject Subject, string Description);
