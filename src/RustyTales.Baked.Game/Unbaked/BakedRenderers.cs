using RustyTales.Presentation.Scene;

namespace RustyTales.Baked.Game;

/// <summary>
/// The Game renderers of the native module domains this build bakes in:
/// none. A build with TalesWorkspaces set compiles a generated list in place
/// of this one (see RustyTales.Baked/Baking.targets).
/// </summary>
public static class BakedRenderers
{
    public static void Register(RendererRegistry renderers)
    {
    }
}
