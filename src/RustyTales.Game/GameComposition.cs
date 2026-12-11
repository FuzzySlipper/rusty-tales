using RustyTales.Baked;
using RustyTales.Baked.Game;
using RustyTales.Core.Domains;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;

namespace RustyTales.Game;

/// <summary>
/// The domains and renderers this build of the Game is baked with. The
/// native module domains baked in (<see cref="BakedDomains"/>, generated from
/// the workspaces the build names) join <see cref="Domains"/> after the
/// built-in ones, and the renderers for the area and figure kinds they
/// declare join <see cref="Renderers"/> (<see cref="BakedRenderers"/>, which
/// calls each module's <c>native/game/</c> <c>Register</c>).
/// Modules load under these domains, and the scene refuses to open when its
/// renderers don't match the kinds they declare.
/// </summary>
internal static class GameComposition
{
    public static DomainRegistry Domains { get; } = TalesDomains.Build(BakedDomains.All);

    public static RendererRegistry Renderers()
    {
        RendererRegistry renderers = RendererRegistry.BuiltIn();
        BakedRenderers.Register(renderers);
        return renderers;
    }
}
