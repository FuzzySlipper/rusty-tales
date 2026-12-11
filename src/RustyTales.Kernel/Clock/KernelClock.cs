namespace RustyTales.Kernel.Clock;

/// <summary>
/// The game's fixed-step clock, in whole milliseconds. Time arrives in chunks of
/// any size (a host's 33 ms frames, a script's <c>wait 500ms</c>, one millisecond
/// at a time) and the clock runs one whole step each time a step's worth has
/// built up, keeping the rest as its remainder. However the time is chunked, the
/// same total runs the same steps.
/// </summary>
/// <remarks>
/// While the game can't take time (it waits on a player's answer, or it has
/// ended), time that arrives is dropped and the remainder goes back to zero, so a
/// block that starts inside one chunk leaves the same clock as one that starts
/// between two smaller chunks.
/// </remarks>
public sealed class KernelClock
{
    /// <summary>The step a campaign gets unless its clock says otherwise; it divides a second.</summary>
    public const int DefaultStepMs = 20;

    public KernelClock(int stepMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(stepMs, 1);
        StepMs = stepMs;
    }

    /// <summary>How long one step is.</summary>
    public int StepMs { get; }

    /// <summary>How many steps have run since the game began; the next step's index.</summary>
    public long Step { get; private set; }

    /// <summary>Time that has arrived but isn't yet a whole step.</summary>
    public int RemainderMs { get; private set; }

    /// <summary>The game time the steps that have run cover.</summary>
    public long ElapsedMs => Step * StepMs;

    /// <summary>Puts the clock where a save left it.</summary>
    public void Restore(long step, int remainderMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(step);
        ArgumentOutOfRangeException.ThrowIfNegative(remainderMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(remainderMs, StepMs);
        Step = step;
        RemainderMs = remainderMs;
    }

    /// <summary>
    /// Adds <paramref name="deltaMs"/> and runs each step it completes, passing the
    /// step's index. Stops, dropping what time is left, once <paramref name="blocked"/>
    /// says the game can't take time. Returns how many steps ran.
    /// </summary>
    public int Advance(int deltaMs, Func<bool> blocked, Action<long> runStep)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deltaMs);
        if (blocked())
        {
            RemainderMs = 0;
            return 0;
        }

        long pending = (long)RemainderMs + deltaMs;
        int ran = 0;
        while (pending >= StepMs)
        {
            pending -= StepMs;
            long index = Step;
            Step++;
            ran++;
            runStep(index);
            if (blocked())
            {
                RemainderMs = 0;
                return ran;
            }
        }

        RemainderMs = (int)pending;
        return ran;
    }

    /// <summary>How long until the clock has run <paramref name="steps"/> more steps.</summary>
    public int MillisecondsUntil(long steps) => (int)Math.Max(0, (steps * StepMs) - RemainderMs);
}

/// <summary>
/// Turns a host's fixed steps (a whole number of steps of a fixed length in
/// seconds, such as the Engine's admitted steps at 30 Hz) into whole
/// milliseconds for <see cref="KernelClock"/>, carrying what's left under a
/// millisecond as whole nanoseconds so nothing is lost between frames.
/// </summary>
public sealed class HostSteps
{
    private const long NanosecondsPerMillisecond = 1_000_000;

    private long _carryNs;

    /// <summary>The whole milliseconds <paramref name="steps"/> host steps of <paramref name="stepSeconds"/> add up to, with earlier carry.</summary>
    public int Milliseconds(uint steps, double stepSeconds)
    {
        if (steps == 0 || stepSeconds <= 0)
        {
            return 0;
        }

        long stepNs = (long)Math.Round(stepSeconds * 1_000_000_000d);
        _carryNs += steps * stepNs;
        long ms = _carryNs / NanosecondsPerMillisecond;
        _carryNs %= NanosecondsPerMillisecond;
        return (int)ms;
    }

    /// <summary>Forgets the carry, for a new game.</summary>
    public void Reset() => _carryNs = 0;
}
