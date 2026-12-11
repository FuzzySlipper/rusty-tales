using System.Text.Json;
using RustyTales.Kernel.Clock;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>A campaign's time: fictional days, exploration steps, and the fixed-step game clock.</summary>
public sealed class CampaignTime
{
    /// <summary>Fictional campaign time in days, advanced by authored training and rest.</summary>
    public decimal Days { get; set; }

    /// <summary>Total exploration steps taken across areas, used for step-duration conditions and wandering checks.</summary>
    public long Steps { get; set; }

    /// <summary>The fixed-step game clock: steps run so far and the time toward the next.</summary>
    public KernelClock Clock { get; set; } = new(KernelClock.DefaultStepMs);

    /// <summary>
    /// The clock a save read, in milliseconds, until the save knows the
    /// campaign's step and restores <see cref="Clock"/> from it
    /// (<see cref="ClockDomain.Restore"/>).
    /// </summary>
    internal (long ElapsedMs, int RemainderMs)? Saved { get; set; }
}

/// <summary>
/// Campaign time and the game clock, saved in the <c>clock</c> section. The
/// clock's step and commands stay the runner's (<c>CampaignRunner.Clock.cs</c>).
/// </summary>
public sealed class ClockDomain : ITalesDomain
{
    private static readonly ClockSection Section = new();

    public string Id => "clock";

    public string Description => "Campaign time: fictional days, exploration steps and the fixed-step game clock, in saves.";

    /// <summary>The campaign's time in <paramref name="state"/>, or null when the module set leaves this domain out.</summary>
    public static CampaignTime? Find(DomainState state) => state.Find(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
    }

    /// <summary>
    /// Builds the clock with the campaign's <paramref name="stepMs"/> and puts it
    /// where the save left it; <paramref name="error"/> takes a path under the
    /// section's state when the saved time isn't whole steps of it.
    /// </summary>
    internal static void Restore(CampaignTime time, int stepMs, Action<string, string> error)
    {
        time.Clock = new KernelClock(stepMs);
        if (time.Saved is not (long elapsedMs, int remainderMs))
        {
            return;
        }

        time.Saved = null;
        if (elapsedMs % stepMs != 0)
        {
            error("elapsed_ms", $"elapsed_ms must be a nonnegative whole number of the campaign's {stepMs} ms clock steps.");
        }
        else if (remainderMs >= stepMs)
        {
            error("remainder_ms", $"remainder_ms must be a whole number of milliseconds from 0 to {stepMs - 1}, under one {stepMs} ms clock step.");
        }
        else
        {
            time.Clock.Restore(elapsedMs / stepMs, remainderMs);
        }
    }

    /// <summary>The <c>clock</c> section: <c>{ "days", "steps"?, "elapsed_ms"?, "remainder_ms"? }</c>.</summary>
    private sealed class ClockSection : StateSection<CampaignTime>
    {
        private static readonly string[] Fields = ["days", "steps", "elapsed_ms", "remainder_ms"];

        public override string Id => "clock";

        public override int Version => 1;

        public override CampaignTime Create() => new();

        public override void Write(Utf8JsonWriter writer, CampaignTime state)
        {
            writer.WriteNumber("days", state.Days);
            if (state.Steps > 0)
            {
                writer.WriteNumber("steps", state.Steps);
            }

            if (state.Clock.Step > 0 || state.Clock.RemainderMs > 0)
            {
                writer.WriteNumber("elapsed_ms", state.Clock.ElapsedMs);
                writer.WriteNumber("remainder_ms", state.Clock.RemainderMs);
            }
        }

        public override CampaignTime Read(JsonElement json, StateReadContext context)
        {
            CampaignTime time = new();
            if (json.ValueKind != JsonValueKind.Object)
            {
                context.Error("$", "The clock state must be an object { \"days\", \"steps\"?, \"elapsed_ms\"?, \"remainder_ms\"? }.");
                return time;
            }

            foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
            {
                context.Error($"$.{property.Name}", $"'{property.Name}' is not a clock field. Fields: {string.Join(", ", Fields)}.");
            }

            if (!json.TryGetProperty("days", out JsonElement days) || days.ValueKind != JsonValueKind.Number || !days.TryGetDecimal(out decimal elapsedDays) || elapsedDays < 0)
            {
                context.Error("$.days", "days must be a nonnegative number of fictional campaign days.");
            }
            else
            {
                time.Days = elapsedDays;
            }

            if (json.TryGetProperty("steps", out JsonElement steps))
            {
                if (steps.ValueKind != JsonValueKind.Number || !steps.TryGetInt64(out long elapsedSteps) || elapsedSteps < 0)
                {
                    context.Error("$.steps", "steps must be a nonnegative whole number of exploration steps.");
                }
                else
                {
                    time.Steps = elapsedSteps;
                }
            }

            bool hasElapsed = json.TryGetProperty("elapsed_ms", out JsonElement elapsed);
            bool hasRemainder = json.TryGetProperty("remainder_ms", out JsonElement remainder);
            if (!hasElapsed && !hasRemainder)
            {
                return time;
            }

            if (!hasElapsed || elapsed.ValueKind != JsonValueKind.Number || !elapsed.TryGetInt64(out long elapsedMs) || elapsedMs < 0)
            {
                context.Error("$.elapsed_ms", "elapsed_ms must be a nonnegative whole number of milliseconds of clock steps run.");
            }
            else if (!hasRemainder || remainder.ValueKind != JsonValueKind.Number || !remainder.TryGetInt32(out int remainderMs) || remainderMs < 0)
            {
                context.Error("$.remainder_ms", "remainder_ms must be a nonnegative whole number of milliseconds toward the next clock step.");
            }
            else
            {
                time.Saved = (elapsedMs, remainderMs);
            }

            return time;
        }
    }
}
