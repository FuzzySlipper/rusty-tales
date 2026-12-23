using Rusty.Engine;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation;

/// <summary>
/// Steered Engine <see cref="SpritePlayback"/> driven by <see cref="SheetAnimationTiming"/>:
/// supports per-frame <c>frame_delays_ms</c>, <c>loop_from</c> restart indices, looping and
/// one-shot modes, static single-frame display, and deterministic headless stepping/inspection.
/// </summary>
public sealed class SheetPlayback : IDisposable
{
    private readonly IGraphicsService _graphics;
    private readonly SpritePlayback _playback;
    private readonly SheetAnimationClip? _clip;
    private readonly int _atlasFrameCount;
    private double _elapsedMs;
    private int _stepIndex;
    private int _currentFrame;
    private bool _disposed;

    private SheetPlayback(
        IGraphicsService graphics,
        SpritePlayback playback,
        SheetAnimationClip? clip,
        int atlasFrameCount,
        int initialFrame)
    {
        _graphics = graphics;
        _playback = playback;
        _clip = clip;
        _atlasFrameCount = Math.Max(1, atlasFrameCount);
        _currentFrame = Math.Clamp(initialFrame, 0, _atlasFrameCount - 1);
    }

    /// <summary>Underlying Engine <see cref="SpritePlayback"/> handle.</summary>
    public SpritePlayback Handle => _playback;

    /// <summary>The clip being played, or <see langword="null"/> when locked to a static frame.</summary>
    public SheetAnimationClip? Clip => _clip;

    /// <summary>Elapsed playback time in seconds.</summary>
    public double ElapsedSeconds => _elapsedMs / 1000.0;

    /// <summary>0-based step index into <see cref="SheetAnimationClip.Frames"/>.</summary>
    public int CurrentStepIndex => _stepIndex;

    /// <summary>Current atlas frame ID shown by the sprite.</summary>
    public int CurrentFrame => _currentFrame;

    /// <summary>Whether a non-looping clip has reached the end of its final frame.</summary>
    public bool IsComplete => _clip is not null && SheetAnimationTiming.IsComplete(_clip, _elapsedMs);

    /// <summary>Creates a steered playback for <paramref name="clip"/> starting at elapsed time 0.</summary>
    public static SheetPlayback Start(
        IGraphicsService graphics,
        Appearance sprite,
        SpriteAtlas atlas,
        int atlasFrameCount,
        SheetAnimationClip clip)
    {
        int count = Math.Max(1, atlasFrameCount);
        SpritePlaybackFrame[] table = new SpritePlaybackFrame[count];
        for (int i = 0; i < count; i++)
        {
            table[i] = new SpritePlaybackFrame((uint)i, 3600);
        }

        SpritePlayback pb = graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
            sprite,
            atlas,
            table,
            ReadOnlyMemory<SpritePlaybackMarker>.Empty,
            SpritePlaybackLoopMode.Loop,
            1));
        graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(pb, SpritePlaybackControl.Start));
        graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(pb, SpritePlaybackControl.Pause));

        int firstFrame = clip.Frames.Length > 0 ? Math.Clamp(clip.Frames[0], 0, count - 1) : 0;
        graphics.SelectSpritePlaybackFrame(new SpritePlaybackFrameSelectionRequest(pb, (uint)firstFrame));
        return new SheetPlayback(graphics, pb, clip, count, firstFrame);
    }

    /// <summary>Creates a static frame-locked playback showing <paramref name="frameIndex"/>.</summary>
    public static SheetPlayback StaticFrame(
        IGraphicsService graphics,
        Appearance sprite,
        SpriteAtlas atlas,
        int atlasFrameCount,
        int frameIndex)
    {
        int count = Math.Max(1, atlasFrameCount);
        int clamped = Math.Clamp(frameIndex, 0, count - 1);
        SpritePlaybackFrame[] table = new SpritePlaybackFrame[count];
        for (int i = 0; i < count; i++)
        {
            table[i] = new SpritePlaybackFrame((uint)i, 3600);
        }

        SpritePlayback pb = graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
            sprite,
            atlas,
            table,
            ReadOnlyMemory<SpritePlaybackMarker>.Empty,
            SpritePlaybackLoopMode.Loop,
            1));
        graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(pb, SpritePlaybackControl.Start));
        graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(pb, SpritePlaybackControl.Pause));
        graphics.SelectSpritePlaybackFrame(new SpritePlaybackFrameSelectionRequest(pb, (uint)clamped));
        return new SheetPlayback(graphics, pb, null, count, clamped);
    }

    /// <summary>Advances the clip clock by <paramref name="deltaSeconds"/>; returns true when the displayed frame changed.</summary>
    public bool Step(double deltaSeconds)
    {
        if (_disposed || _clip is null || _clip.Frames.Length <= 1 || deltaSeconds <= 0)
        {
            return false;
        }

        _elapsedMs += deltaSeconds * 1000.0;
        int nextStep = SheetAnimationTiming.SampleStepIndex(_clip, _elapsedMs);
        int nextFrame = Math.Clamp(_clip.Frames[nextStep], 0, _atlasFrameCount - 1);
        _stepIndex = nextStep;
        if (nextFrame == _currentFrame)
        {
            return false;
        }

        _currentFrame = nextFrame;
        _graphics.SelectSpritePlaybackFrame(new SpritePlaybackFrameSelectionRequest(_playback, (uint)nextFrame));
        return true;
    }

    /// <summary>Advances via <paramref name="frames"/> (using world or presentation clock).</summary>
    public bool Tick(PlaybackFrames frames, bool usePresentClock = false)
    {
        double dt = usePresentClock
            ? (frames.PresentDeltaSeconds > 0 ? frames.PresentDeltaSeconds : frames.DeltaSeconds)
            : (frames.DeltaSeconds > 0 ? frames.DeltaSeconds : frames.PresentDeltaSeconds);
        return Step(dt);
    }

    /// <summary>Seeks the clip clock to <paramref name="elapsedMs"/> milliseconds and updates the displayed frame; returns true when the frame changed.</summary>
    public bool SeekToMs(double elapsedMs)
    {
        if (_disposed || _clip is null || _clip.Frames.Length == 0)
        {
            return false;
        }

        _elapsedMs = Math.Max(0.0, elapsedMs);
        int nextStep = SheetAnimationTiming.SampleStepIndex(_clip, _elapsedMs);
        int nextFrame = Math.Clamp(_clip.Frames[nextStep], 0, _atlasFrameCount - 1);
        _stepIndex = nextStep;
        if (nextFrame == _currentFrame)
        {
            return false;
        }

        _currentFrame = nextFrame;
        _graphics.SelectSpritePlaybackFrame(new SpritePlaybackFrameSelectionRequest(_playback, (uint)nextFrame));
        return true;
    }

    /// <summary>Seeks the clip clock to <paramref name="elapsedSeconds"/> seconds and updates the displayed frame; returns true when the frame changed.</summary>
    public bool SeekToSeconds(double elapsedSeconds) => SeekToMs(elapsedSeconds * 1000.0);

    /// <summary>Jumps immediately to a specific atlas <paramref name="frameIndex"/>.</summary>
    public bool SelectFrame(int frameIndex)
    {
        if (_disposed)
        {
            return false;
        }

        int clamped = Math.Clamp(frameIndex, 0, _atlasFrameCount - 1);
        if (clamped == _currentFrame)
        {
            return false;
        }

        _currentFrame = clamped;
        _graphics.SelectSpritePlaybackFrame(new SpritePlaybackFrameSelectionRequest(_playback, (uint)clamped));
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _playback.Dispose();
    }
}
