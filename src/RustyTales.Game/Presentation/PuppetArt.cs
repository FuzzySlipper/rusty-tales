using System.Numerics;
using Rusty.Engine;

namespace RustyTales.Game.Presentation;

/// <summary>
/// A figure sheet's Catchlight puppet (<c>"puppet"</c>, a <c>.clm</c> file),
/// shown through the Engine's trial <c>Puppets</c> service. Every Puppets call
/// the product makes is here, so dropping the trial means deleting this class
/// and <see cref="SpriteArt.Puppet"/>, and the baked sheet frames take over.
/// </summary>
internal sealed class PuppetArt : IDisposable
{
    // Texels along the puppet texture's taller side; enough for a figure filling most of the view's height.
    private const uint TextureSide = 512;

    private readonly IPuppetsService _puppets;
    private readonly PuppetResource _resource;
    private readonly Vector4 _bounds;
    private readonly HashSet<string> _clips;

    private PuppetArt(IPuppetsService puppets, PuppetResourceInfo info)
    {
        _puppets = puppets;
        _resource = info.Resource;
        _bounds = info.Bounds;
        _clips = puppets.ReadPuppetClips(info.Resource).ToArray().Select(clip => clip.Name).ToHashSet(StringComparer.Ordinal);
    }

    public static PuppetArt Load(IPuppetsService puppets, byte[] clm)
    {
        return new PuppetArt(puppets, puppets.CreatePuppetResource(new PuppetResourceCreateRequest(clm)));
    }

    public bool HasClip(string clip) => _clips.Contains(clip);

    /// <summary>
    /// A new figure scaled so that everything its clips draw is
    /// <paramref name="height"/> cells tall, the same size as the sheet baked
    /// from it, standing on the lowest point they draw at puppet x = 0 (where
    /// the baked sheet's anchor lands; puppet-studio's y = 0 is the bottom of
    /// the source canvas, below the feet). It holds <paramref name="held"/>
    /// puppet params, such as a wardrobe's outfit and head; the clips don't key them.
    /// </summary>
    public Appearance CreateFigure(float height, BillboardMode billboard, IReadOnlyDictionary<string, int> held)
    {
        float width = _bounds.Z;
        float tall = _bounds.W;
        float perUnit = height / tall;
        (uint textureWidth, uint textureHeight) = width >= tall
            ? (TextureSide, Math.Max(1, (uint)MathF.Round(TextureSide * tall / width)))
            : (Math.Max(1, (uint)MathF.Round(TextureSide * width / tall)), TextureSide);
        Appearance figure = _puppets.CreatePuppetAppearance(new PuppetAppearanceRequest(
            _resource, new Vector2(0, _bounds.Y), new Vector2(perUnit, perUnit), billboard, SpriteSizeMode.World,
            SpriteDepthPolicy.Default, new Color(1, 1, 1, 1), textureWidth, textureHeight));
        Hold(figure, held);
        return figure;
    }

    /// <summary>Sets <paramref name="held"/> puppet params on a figure made from this puppet.</summary>
    public void Hold(Appearance figure, IReadOnlyDictionary<string, int> held)
    {
        foreach ((string param, int value) in held)
        {
            _puppets.SetPuppetParameter(new PuppetParameterRequest(figure, param, value));
        }
    }

    /// <summary>
    /// Plays <paramref name="clip"/> on <paramref name="figure"/>: starts its
    /// playback, or switches <paramref name="current"/> to the clip from its
    /// first frame. Returns the playback, or null when the puppet has no such clip.
    /// </summary>
    public PuppetPlayback? Play(Appearance figure, PuppetPlayback? current, string clip, bool loop)
    {
        if (!_clips.Contains(clip))
        {
            return null;
        }

        PuppetPlaybackLoopMode mode = loop ? PuppetPlaybackLoopMode.Loop : PuppetPlaybackLoopMode.Once;
        if (current is null)
        {
            return _puppets.CreatePuppetPlayback(new PuppetPlaybackCreateRequest(figure, clip, mode, 1));
        }

        _puppets.ControlPuppetPlayback(new PuppetPlaybackControlRequest(current, PuppetPlaybackControl.Play, clip, mode, 1));
        return current;
    }

    /// <summary>Steps <paramref name="playback"/> by this update and returns its clip time; the pose changes when the time does.</summary>
    public double Advance(PuppetPlayback playback)
    {
        return _puppets.AdvancePuppetPlayback(new PuppetPlaybackAdvanceRequest(playback)).Time;
    }

    public void Dispose() => _resource.Dispose();
}
