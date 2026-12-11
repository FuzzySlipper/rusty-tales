using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>An area's clock: whether time runs on its own, and the grid beat and cooldowns when it does.</summary>
public sealed record AreaClock(
    string Mode,
    int TickMs,
    int PartyCooldownTicks,
    int HostileCooldownTicks)
{
    public const string RealTime = "real_time";

    /// <summary>Whether game time runs on the clock here, rather than only with commands.</summary>
    public bool IsRealTime => string.Equals(Mode, RealTime, StringComparison.Ordinal);
}

public sealed partial class CampaignRunner
{
    private const int DefaultTickMs = 600;
    private const int DefaultPartyCooldownTicks = 2;
    private const int DefaultHostileCooldownTicks = 3;

    private readonly HashSet<string> _held = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether the player has paused the clock. Pausing holds time: nothing
    /// advances, and the step remainder waits. It is the session's, not the
    /// game's, so saves don't keep it.
    /// </summary>
    public bool Paused { get; set; }

    /// <summary>The continuous inputs held now (<c>hold forward</c>); clock steps see them. Saves don't keep them.</summary>
    public IReadOnlySet<string> HeldInputs => _held;

    /// <summary>The clock step a command taken now applies at: how many steps have run.</summary>
    public long Step => _state.Clock.Step;

    /// <summary>The campaign clock's fixed step: <c>clock.step_ms</c>, else <see cref="KernelClock.DefaultStepMs"/>.</summary>
    public static int StepMsOf(Definition campaign) =>
        campaign.Json.TryGetProperty("clock", out JsonElement clock) && clock.TryGetProperty("step_ms", out JsonElement stepMs) && stepMs.GetInt32() >= 1
            ? stepMs.GetInt32()
            : KernelClock.DefaultStepMs;

    /// <summary>
    /// Resolves the active clock for <paramref name="area"/> (or the current area),
    /// falling back from <c>area.clock</c> to <c>campaign.clock</c>, else turn-based (<c>"turn"</c>).
    /// </summary>
    public AreaClock EvaluateClock(Definition? area = null)
    {
        Definition targetArea = area ?? _state.Area;
        if (targetArea.Json.TryGetProperty("clock", out JsonElement areaClock))
        {
            return ReadClock(areaClock);
        }

        if (_state.Campaign.Json.TryGetProperty("clock", out JsonElement campClock))
        {
            return ReadClock(campClock);
        }

        return new AreaClock("turn", DefaultTickMs, DefaultPartyCooldownTicks, DefaultHostileCooldownTicks);
    }

    private static AreaClock ReadClock(JsonElement clock)
    {
        string mode = clock.TryGetProperty("mode", out JsonElement modeEl) ? modeEl.GetString()! : "turn";
        int tickMs = clock.TryGetProperty("tick_ms", out JsonElement msEl) ? Math.Max(1, msEl.GetInt32()) : DefaultTickMs;
        int partyCd = clock.TryGetProperty("party_cooldown_ticks", out JsonElement pEl) ? Math.Max(1, pEl.GetInt32()) : DefaultPartyCooldownTicks;
        int hostileCd = clock.TryGetProperty("hostile_cooldown_ticks", out JsonElement hEl) ? Math.Max(1, hEl.GetInt32()) : DefaultHostileCooldownTicks;
        return new AreaClock(mode, tickMs, partyCd, hostileCd);
    }

    /// <summary>
    /// Advances game time by <paramref name="deltaMs"/>: runs every whole clock
    /// step it completes, each through the registered domains' clock phases with
    /// dice keyed by the step's index. Time doesn't run while paused, while the
    /// game waits on the player, in a turn-based area, or once the game ends.
    /// </summary>
    public List<PlayFact> Advance(int deltaMs, ITalesRandom random)
    {
        List<PlayFact> facts = [];
        if (Paused)
        {
            return facts;
        }

        _state.Clock.Advance(deltaMs, ClockBlocked, index => RunClockStep(index, random, facts));
        return facts;
    }

    private bool ClockBlocked() => _state.Ended || IsAwaitingInput() || !EvaluateClock(_state.Area).IsRealTime;

    private void RunClockStep(long index, ITalesRandom random, List<PlayFact> facts)
    {
        using ITalesRandomStream stream = random.CreateScoped(_state.Seed, $"tales.clock.{index}");
        DiceRoller dice = new(random, stream);
        CampaignContext context = new(this, dice, facts);
        ClockTick tick = new(index, _state.Clock.StepMs, _held);
        foreach (ClockStep step in _rules.Domains.ClockSteps)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            step.Run(context, tick);
        }

        RecordExploredCells();
        Domains.Tactics.PartyFormation.Settle(_rules, _state);
    }

    /// <summary>The grid beat, run by the grid world's clock step when <paramref name="tick"/> ends on the area's tick_ms.</summary>
    internal void GridBeat(ClockTick tick, DiceRoller dice, List<PlayFact> facts)
    {
        AreaClock clock = EvaluateClock(_state.Area);
        if (clock.IsRealTime && tick.Ends(clock.TickMs))
        {
            RunSingleTick(dice, facts);
        }
    }

    /// <summary>
    /// The clock's own commands, which aren't game commands and don't use a
    /// command's dice: <c>wait</c>, <c>pause</c>, <c>resume</c>, <c>hold</c>,
    /// <c>release</c> and, in a real-time area, <c>tick</c>. Null when
    /// <paramref name="command"/> is none of them.
    /// </summary>
    private List<PlayFact>? ClockCommand(string command, ITalesRandom random)
    {
        string[] words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            return null;
        }

        switch (words[0].ToLowerInvariant())
        {
            case "wait":
                if (words.Length != 2 || ParseDuration(words[1]) is not int waitMs)
                {
                    return [new RefusedFact("Usage: wait <duration>, such as wait 500ms or wait 1.2s.")];
                }

                return Wait(waitMs, random);
            case "tick" when EvaluateClock(_state.Area).IsRealTime:
                int beats = 1;
                if (words.Length > 2 || (words.Length == 2 && (!int.TryParse(words[1], out beats) || beats < 1)))
                {
                    return [new RefusedFact("Usage: tick [n] runs the clock to the n-th next grid beat.")];
                }

                return Wait(MillisecondsToBeat(beats), random);
            case "pause" when words.Length == 1:
                Paused = true;
                return [];
            case "resume" when words.Length == 1:
                Paused = false;
                return [];
            case "hold":
                if (words.Length != 2)
                {
                    return [new RefusedFact("Usage: hold <input>, such as hold forward; release <input> lets go.")];
                }

                _held.Add(words[1].ToLowerInvariant());
                return [];
            case "release":
                if (words.Length > 2)
                {
                    return [new RefusedFact("Usage: release <input>, or release alone to let go of everything held.")];
                }

                if (words.Length == 1)
                {
                    _held.Clear();
                }
                else
                {
                    _held.Remove(words[1].ToLowerInvariant());
                }

                return [];
            default:
                return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="command"/> passes game time (<c>wait</c>, or <c>tick</c>
    /// in a real-time area). A recorder keeps the steps it runs rather than its
    /// words, since a host's own time may have left part of a step before it.
    /// </summary>
    public bool PassesTime(string command)
    {
        if (_state.Ended || _state.PendingCombat is not null)
        {
            return false;
        }

        string[] words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length > 0
            && (words[0].Equals("wait", StringComparison.OrdinalIgnoreCase)
                || (words[0].Equals("tick", StringComparison.OrdinalIgnoreCase) && EvaluateClock(_state.Area).IsRealTime));
    }

    private List<PlayFact> Wait(int ms, ITalesRandom random)
    {
        if (!EvaluateClock(_state.Area).IsRealTime)
        {
            return [new RefusedFact("Time passes here only with commands: this area's clock is turn-based.")];
        }

        if (Paused)
        {
            return [new TextFact("The clock is paused; no time passes. Resume it with resume.")];
        }

        return Advance(ms, random);
    }

    /// <summary>How long until the <paramref name="beats"/>-th next grid beat in this area.</summary>
    private int MillisecondsToBeat(int beats)
    {
        int tickMs = EvaluateClock(_state.Area).TickMs;
        KernelClock clock = _state.Clock;
        long next = ((clock.ElapsedMs / tickMs) + beats) * tickMs;
        return (int)Math.Min(int.MaxValue, next - clock.ElapsedMs - clock.RemainderMs);
    }

    /// <summary>A duration in whole milliseconds: <c>500ms</c>, <c>1.2s</c>, <c>2s</c>. Null when it isn't one.</summary>
    public static int? ParseDuration(string text)
    {
        if (text.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(text[..^2], NumberStyles.None, CultureInfo.InvariantCulture, out int ms) ? ms : null;
        }

        if (text.EndsWith('s') || text.EndsWith('S'))
        {
            if (!decimal.TryParse(text[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds))
            {
                return null;
            }

            decimal ms = seconds * 1000m;
            return ms == decimal.Truncate(ms) && ms <= int.MaxValue ? (int)ms : null;
        }

        return null;
    }
}
