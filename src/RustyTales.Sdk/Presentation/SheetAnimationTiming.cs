using System.Text.Json;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Sdk.Presentation;

/// <summary>
/// A parsed sheet animation clip with per-frame durations in milliseconds,
/// optional <see cref="LoopFrom"/> restart index, and effective fallback FPS.
/// </summary>
public sealed record SheetAnimationClip(
    int[] Frames,
    double[] FrameDelaysMs,
    bool Loop,
    int LoopFrom,
    double EffectiveFps,
    bool HasExplicitDelays)
{
    /// <summary>Total duration of one full pass across <see cref="Frames"/> in milliseconds.</summary>
    public double TotalDurationMs { get; } = Sum(FrameDelaysMs, 0, FrameDelaysMs.Length);

    /// <summary>Duration of the one-time intro prefix <c>frames[0 .. LoopFrom - 1]</c> in milliseconds.</summary>
    public double IntroDurationMs { get; } = Sum(FrameDelaysMs, 0, Math.Clamp(LoopFrom, 0, FrameDelaysMs.Length));

    /// <summary>Duration of the repeating loop tail <c>frames[LoopFrom ..]</c> in milliseconds.</summary>
    public double LoopDurationMs { get; } = Sum(FrameDelaysMs, Math.Clamp(LoopFrom, 0, FrameDelaysMs.Length), FrameDelaysMs.Length);

    /// <summary>Total duration of one full pass in seconds.</summary>
    public double TotalDurationSeconds => TotalDurationMs / 1000.0;

    /// <summary>Returns a copy of this clip with <see cref="Loop"/> overridden.</summary>
    public SheetAnimationClip WithLoop(bool loop) =>
        loop == Loop ? this : this with { Loop = loop };

    /// <summary>
    /// Returns a copy of this clip whose per-frame delays are proportionally scaled
    /// to sum to <paramref name="durationSeconds"/> while preserving relative frame weights.
    /// </summary>
    public SheetAnimationClip ScaledToDuration(double durationSeconds)
    {
        double targetMs = durationSeconds * 1000.0;
        if (Frames.Length == 0 || targetMs <= 0.0 || Math.Abs(TotalDurationMs - targetMs) <= 1e-9)
        {
            return this;
        }

        double[] scaled = new double[Frames.Length];
        if (TotalDurationMs > 0.0)
        {
            double factor = targetMs / TotalDurationMs;
            for (int i = 0; i < Frames.Length; i++)
            {
                scaled[i] = FrameDelaysMs[i] * factor;
            }
        }
        else
        {
            double each = targetMs / Frames.Length;
            for (int i = 0; i < Frames.Length; i++)
            {
                scaled[i] = each;
            }
        }

        double effectiveFps = (Frames.Length * 1000.0) / targetMs;
        return new SheetAnimationClip(Frames, scaled, Loop, LoopFrom, effectiveFps, HasExplicitDelays);
    }

    private static double Sum(double[] values, int start, int end)
    {
        double total = 0;
        for (int i = start; i < end; i++)
        {
            total += values[i];
        }

        return total;
    }
}

/// <summary>
/// Deterministic timing parser and frame sampler for sheet animations supporting
/// uniform <c>fps</c>, per-frame <c>frame_delays_ms</c> (taking precedence over <c>fps</c>),
/// <c>loop</c>, and <c>loop_from</c> (0-based frame index where looping resumes after the first pass).
/// Shared across Core, Presentation, Game, CLI, and headless tests.
/// </summary>
public static class SheetAnimationTiming
{
    /// <summary>Parses a validated sheet animation JSON object into a <see cref="SheetAnimationClip"/>.</summary>
    public static SheetAnimationClip Parse(JsonElement animation)
    {
        int[] frames = animation.GetProperty("frames").EnumerateArray().Select(f => f.GetInt32()).ToArray();
        bool loop = !animation.TryGetProperty("loop", out JsonElement loopEl) || loopEl.GetBoolean();
        int loopFrom = animation.TryGetProperty("loop_from", out JsonElement loopFromEl)
            ? Math.Clamp(loopFromEl.GetInt32(), 0, Math.Max(0, frames.Length - 1))
            : 0;

        bool hasDelays = animation.TryGetProperty("frame_delays_ms", out JsonElement delaysEl)
            && delaysEl.ValueKind == JsonValueKind.Array
            && delaysEl.GetArrayLength() == frames.Length;

        double[] delaysMs = new double[frames.Length];
        double authoredFps = animation.TryGetProperty("fps", out JsonElement fpsEl) && fpsEl.ValueKind == JsonValueKind.Number
            ? fpsEl.GetDouble()
            : 0;

        if (hasDelays)
        {
            double sum = 0;
            int idx = 0;
            foreach (JsonElement d in delaysEl.EnumerateArray())
            {
                double ms = Math.Max(0.1, d.GetDouble());
                delaysMs[idx++] = ms;
                sum += ms;
            }

            double effectiveFps = authoredFps > 0
                ? authoredFps
                : (frames.Length > 0 && sum > 0 ? (frames.Length * 1000.0) / sum : 1.0);
            return new SheetAnimationClip(frames, delaysMs, loop, loopFrom, effectiveFps, HasExplicitDelays: true);
        }

        double fps = authoredFps > 0 ? authoredFps : 1.0;
        double uniformMs = 1000.0 / fps;
        for (int i = 0; i < delaysMs.Length; i++)
        {
            delaysMs[i] = uniformMs;
        }

        return new SheetAnimationClip(frames, delaysMs, loop, loopFrom, fps, HasExplicitDelays: false);
    }

    /// <summary>Reads all declared animations from an <c>animations</c> JSON object.</summary>
    public static Dictionary<string, SheetAnimationClip> ReadAll(JsonElement animationsObject)
    {
        Dictionary<string, SheetAnimationClip> clips = new(StringComparer.Ordinal);
        if (animationsObject.ValueKind != JsonValueKind.Object)
        {
            return clips;
        }

        foreach (JsonProperty entry in animationsObject.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.Object)
            {
                clips[entry.Name] = Parse(entry.Value);
            }
        }

        return clips;
    }

    /// <summary>Tries to read the first declared animation on a sheet <paramref name="asset"/>.</summary>
    public static bool TryReadFirst(IDefinition asset, out string name, out SheetAnimationClip clip)
    {
        if (asset.Json.TryGetProperty("animations", out JsonElement animations)
            && animations.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in animations.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.Object)
                {
                    name = entry.Name;
                    clip = Parse(entry.Value);
                    return true;
                }
            }
        }

        name = string.Empty;
        clip = null!;
        return false;
    }

    /// <summary>Tries to read the named animation on a sheet <paramref name="asset"/>.</summary>
    public static bool TryReadNamed(IDefinition asset, string name, out SheetAnimationClip clip)
    {
        if (asset.Json.TryGetProperty("animations", out JsonElement animations)
            && animations.ValueKind == JsonValueKind.Object
            && animations.TryGetProperty(name, out JsonElement entry)
            && entry.ValueKind == JsonValueKind.Object)
        {
            clip = Parse(entry);
            return true;
        }

        clip = null!;
        return false;
    }

    /// <summary>
    /// Computes the 0-based step index into <see cref="SheetAnimationClip.Frames"/> active at
    /// <paramref name="elapsedMs"/> milliseconds.
    /// </summary>
    public static int SampleStepIndex(SheetAnimationClip clip, double elapsedMs)
    {
        int count = clip.Frames.Length;
        if (count <= 1)
        {
            return 0;
        }

        double t = Math.Max(0.0, elapsedMs);
        if (!clip.Loop)
        {
            if (t >= clip.TotalDurationMs)
            {
                return count - 1;
            }

            return FindInRange(clip.FrameDelaysMs, 0, count, t);
        }

        int loopFrom = Math.Clamp(clip.LoopFrom, 0, count - 1);
        double introMs = clip.IntroDurationMs;
        if (loopFrom > 0 && t < introMs)
        {
            return FindInRange(clip.FrameDelaysMs, 0, loopFrom, t);
        }

        double loopDuration = clip.LoopDurationMs;
        if (loopDuration <= 0.0)
        {
            return loopFrom;
        }

        double loopElapsed = (t - introMs) % loopDuration;
        if (loopElapsed < 0.0)
        {
            loopElapsed += loopDuration;
        }

        return FindInRange(clip.FrameDelaysMs, loopFrom, count, loopElapsed);
    }

    /// <summary>Computes the atlas frame ID active at <paramref name="elapsedMs"/> milliseconds.</summary>
    public static int SampleFrame(SheetAnimationClip clip, double elapsedMs)
    {
        if (clip.Frames.Length == 0)
        {
            return 0;
        }

        return clip.Frames[SampleStepIndex(clip, elapsedMs)];
    }

    /// <summary>Computes the atlas frame ID active at <paramref name="elapsedSeconds"/> seconds.</summary>
    public static int SampleFrameAtSeconds(SheetAnimationClip clip, double elapsedSeconds) =>
        SampleFrame(clip, elapsedSeconds * 1000.0);

    /// <summary>Returns true when a non-looping clip has reached or passed the end of its final frame.</summary>
    public static bool IsComplete(SheetAnimationClip clip, double elapsedMs) =>
        !clip.Loop && elapsedMs >= clip.TotalDurationMs;

    private static int FindInRange(double[] delaysMs, int start, int endExclusive, double offsetMs)
    {
        double accum = 0.0;
        for (int i = start; i < endExclusive; i++)
        {
            accum += delaysMs[i];
            if (offsetMs < accum)
            {
                return i;
            }
        }

        return Math.Max(start, endExclusive - 1);
    }
}
