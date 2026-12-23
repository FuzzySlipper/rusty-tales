using Rusty.Engine;

namespace RustyTales.Presentation;

/// <summary>
/// Advances sprite playbacks and says when one moved to another frame. The
/// renderer shows a playback's frame as of the latest published snapshot, so
/// a scene republishes when this reports a change; animations then show at
/// their own rate rather than only when something else publishes.
/// </summary>
public sealed class PlaybackFrames(IGraphicsService graphics)
{
    private readonly Dictionary<SpritePlayback, uint> _shown = [];

    /// <summary>Elapsed world seconds for the current update step, used by frame-steered figures such as animated <c>directional_stills</c> and sheet playbacks.</summary>
    public double DeltaSeconds { get; private set; }

    /// <summary>Elapsed presentation (host) seconds for the current update step, used by UI pictures and vignettes that animate while world time holds.</summary>
    public double PresentDeltaSeconds { get; private set; }

    /// <summary>Sets the elapsed time for the current update step.</summary>
    public void SetDelta(double seconds, double presentSeconds = -1)
    {
        DeltaSeconds = Math.Max(0, seconds);
        PresentDeltaSeconds = presentSeconds >= 0 ? presentSeconds : DeltaSeconds;
    }

    /// <summary>Advances <paramref name="playback"/>; true when its frame differs from the one last published.</summary>
    public bool Advance(SpritePlayback playback)
    {
        uint frame = graphics.AdvanceSpritePlayback(new SpritePlaybackAdvanceRequest(playback)).Readout.FrameId;
        if (_shown.TryGetValue(playback, out uint shown) && shown == frame)
        {
            return false;
        }

        _shown[playback] = frame;
        return true;
    }

    /// <summary>Forgets every playback; call when a new snapshot replaces what was shown.</summary>
    public void Published() => _shown.Clear();
}
