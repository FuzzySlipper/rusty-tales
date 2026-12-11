using RustyTales.Core.Domains;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;

namespace RustyTales.Game;

/// <summary>
/// The domains and renderers this build of the Game is baked with. A native
/// domain baked into Tales joins <see cref="Domains"/> (through
/// <see cref="TalesDomains.Build"/>), and the renderers for the area and
/// figure kinds it declares join <see cref="Renderers"/>
/// (<see cref="RendererRegistry.AddArea"/>, <see cref="RendererRegistry.AddFigure"/>).
/// Modules load under these domains, and the scene refuses to open when its
/// renderers don't match the kinds they declare.
/// </summary>
internal static class GameComposition
{
    public static DomainRegistry Domains => TalesDomains.Default;

    public static RendererRegistry Renderers() => RendererRegistry.BuiltIn();
}
