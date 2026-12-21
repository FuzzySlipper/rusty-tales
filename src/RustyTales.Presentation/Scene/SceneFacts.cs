using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// What a scene publishes in one Engine appearance change: every visible
/// object, and the joints of animated figures that held objects ride on.
/// Renderers add to it; the scene publishes it once per step.
/// </summary>
public sealed class SceneFacts(List<AppearanceFact> appearances, List<MeshJointAttachment> jointAttachments, RenderLayer layer = RenderLayer.Scene)
{
    public SceneFacts()
        : this([], [])
    {
    }

    public List<AppearanceFact> Appearances { get; } = appearances;

    public List<MeshJointAttachment> JointAttachments { get; } = jointAttachments;

    /// <summary>Presentation layer for figures and attachments emitted into this view (<see cref="RenderLayer.Scene"/> or <see cref="RenderLayer.Viewmodel"/>).</summary>
    public RenderLayer Layer { get; } = layer;
}
