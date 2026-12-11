using RustyTales.Presentation.Scene;

namespace Volley.Native.Game;

/// <summary>
/// The Game's half of the volley domain: the renderer for the
/// <see cref="Ranks.Kind"/> figure kind it declares. Only the Game compiles
/// native/game/; the domain's rules stay in native/ where `tales` reaches them.
/// </summary>
public static class VolleyRenderers
{
    public static void Register(RendererRegistry renderers)
    {
        renderers.AddFigure(Ranks.Kind, services => new RankFigureRenderer(services));
    }
}

/// <summary>A front rank, drawn for now as the rank's sheet on a billboard.</summary>
internal sealed class RankFigureRenderer(SceneServices services) : IFigureRenderer
{
    private readonly BillboardFigureRenderer _sheet = new(services);

    public string Kind => Ranks.Kind;

    public IFigure? Create(FigureRequest request) => _sheet.Create(request);
}
