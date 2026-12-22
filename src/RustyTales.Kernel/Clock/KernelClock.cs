namespace RustyTales.Kernel.Clock;

/// <summary>
/// The game's fixed-step clock, in whole milliseconds. Time arrives in chunks of
/// any size (a host's 60 Hz frames, a script's <c>wait 500ms</c>, one millisecond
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

    /// <summary>Whole milliseconds jumped discretely (rest, travel, training, multi-hour wait) without running per-step loops.</summary>
    public long JumpMs { get; private set; }

    /// <summary>The total game clock time covered by steps run plus discrete jumps.</summary>
    public long ElapsedMs => checked((Step * StepMs) + JumpMs);

    /// <summary>
    /// While work that fell due before now is caught up (a pulse a jump passed over), the
    /// time it was due; null the rest of the time. What the work does happens then, not at
    /// <see cref="ElapsedMs"/>. Never saved: catching up always finishes first.
    /// </summary>
    public long? CatchingUpAtMs { get; set; }

    /// <summary>Puts the clock where a save left it.</summary>
    public void Restore(long step, int remainderMs, long jumpMs = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(step);
        ArgumentOutOfRangeException.ThrowIfNegative(remainderMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(remainderMs, StepMs);
        ArgumentOutOfRangeException.ThrowIfNegative(jumpMs);
        Step = step;
        RemainderMs = remainderMs;
        JumpMs = jumpMs;
    }

    /// <summary>Advances <see cref="ElapsedMs"/> by <paramref name="deltaMs"/> discretely without running per-step ticks.</summary>
    public void Jump(long deltaMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deltaMs);
        JumpMs = checked(JumpMs + deltaMs);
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
/// seconds, such as the Engine's admitted steps at 60 Hz) into whole
/// milliseconds for <see cref="KernelClock"/>. It counts the steps and works the
/// total out from the count, never from rounded step lengths, so 15 steps at
/// 30 Hz and 30 at 60 Hz are both exactly 500 ms, as <c>wait 500ms</c> is.
/// </summary>
public sealed class HostSteps
{
    private double _stepSeconds;
    private long _steps;
    private long _milliseconds;

    /// <summary>The whole milliseconds <paramref name="steps"/> more host steps of <paramref name="stepSeconds"/> add, with what earlier steps left under a millisecond.</summary>
    public int Milliseconds(uint steps, double stepSeconds)
    {
        if (steps == 0 || stepSeconds <= 0)
        {
            return 0;
        }

        if (stepSeconds != _stepSeconds)
        {
            // A new step length starts a new count; what the old one left under a millisecond is dropped.
            _stepSeconds = stepSeconds;
            _steps = 0;
            _milliseconds = 0;
        }

        _steps += steps;
        long total = TotalMilliseconds(_steps, stepSeconds);
        int added = (int)(total - _milliseconds);
        _milliseconds = total;
        return added;
    }

    /// <summary>Forgets the count, for a new game.</summary>
    public void Reset()
    {
        _stepSeconds = 0;
        _steps = 0;
        _milliseconds = 0;
    }

    /// <summary>
    /// The whole milliseconds in <paramref name="steps"/> steps. At a whole
    /// number of steps a second (30 Hz, 60 Hz) it is exact integer arithmetic;
    /// any other rate rounds the product once, not each step.
    /// </summary>
    private static long TotalMilliseconds(long steps, double stepSeconds)
    {
        double rate = 1d / stepSeconds;
        long hertz = (long)Math.Round(rate);
        if (hertz > 0 && Math.Abs(rate - hertz) < 1e-6 * rate)
        {
            return steps * 1000 / hertz;
        }

        return (long)Math.Floor((steps * stepSeconds * 1000d) + 1e-6);
    }
}
