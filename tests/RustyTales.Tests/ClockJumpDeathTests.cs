using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// Damage from a burning object lands when each pulse was due, whether the time passes in
/// clock steps or in one jump (#12087): a stove deals 2 every 3 seconds to a dummy with 10
/// health, which dies at 15 seconds and leaves a corpse for 50 seconds.
/// </summary>
public sealed class ClockJumpDeathTests
{
    private sealed class ScheduledProbeState
    {
        public int Count { get; set; }
        public List<long> Rolls { get; } = [];
    }

    private sealed class ScheduledProbeSection : StateSection<ScheduledProbeState>
    {
        public override string Id => "scheduled_probe";
        public override int Version => 1;
        public override ScheduledProbeState Create() => new();

        public override void Write(Utf8JsonWriter writer, ScheduledProbeState state)
        {
            writer.WriteNumber("count", state.Count);
            writer.WriteStartArray("rolls");
            foreach (long roll in state.Rolls)
            {
                writer.WriteNumberValue(roll);
            }

            writer.WriteEndArray();
        }

        public override ScheduledProbeState Read(JsonElement json, StateReadContext context)
        {
            ScheduledProbeState state = new() { Count = json.GetProperty("count").GetInt32() };
            state.Rolls.AddRange(json.GetProperty("rolls").EnumerateArray().Select(value => value.GetInt64()));
            return state;
        }
    }

    private sealed class ScheduledProbeDomain(ScheduledProbeSection section) : ITalesDomain
    {
        public string Id => "scheduled_probe";
        public string Description => "A small domain with scheduled work.";

        public void Register(DomainRegistration registration)
        {
            registration.StateSection(section);
            registration.ClockWork(new ClockWork("probe.beat", ClockPhase.Effects,
                context => context.State.Get(section).Count < 3
                    ? new ClockDeadline(ClockTimeBasis.Simulation, (context.State.Get(section).Count + 1) * 1_000L)
                    : null,
                context =>
                {
                    ScheduledProbeState state = context.State.Get(section);
                    state.Count++;
                    state.Rolls.Add(context.Dice.Roll(1, 100));
                    context.Emit(new TextFact($"beat:{context.NowMs}"));
                }));
        }
    }

    [Theory]
    [InlineData(false, "wait 60s")]
    [InlineData(false, "wait 1m")]
    [InlineData(true, "wait 1m")]
    [InlineData(false, "wait 3s", "wait 1m")]
    [InlineData(true, "wait 3s", "wait 1m")]
    public void ADeathDuringAWaitIsTimedWhenItHappened(bool saveBeforeLast, params string[] waits)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        List<PlayFact> facts = [];
        for (int i = 0; i < waits.Length; i++)
        {
            if (saveBeforeLast && i == waits.Length - 1)
            {
                runner = Reload(set, runner);
            }

            facts.AddRange(runner.Execute(waits[i], DeterministicRandom.Shared));
        }

        Assert.Equal(15_000, Assert.Single(facts.OfType<MemberDownFact>()).AtMs);
        Assert.Equal(15_000, Assert.Single(facts.OfType<BodyDefeatedFact>()).AtMs);
        TacticsState tactics = runner.State.Domains.Get(TacticsDomain.Section);
        Assert.Equal(65_000, Assert.Single(tactics.Fallen).ExpiresAtMs);

        runner.Execute("wait 6s", DeterministicRandom.Shared);
        Assert.Empty(tactics.Fallen);
    }

    /// <summary>With a calendar at half speed, 30 game seconds take 60 seconds of clock time, so the fifth pulse is due at 30 seconds.</summary>
    [Theory]
    [InlineData(false, "wait 60s")]
    [InlineData(false, "wait 0.5m")]
    [InlineData(true, "wait 0.5m")]
    [InlineData(false, "wait 6s", "wait 0.5m")]
    [InlineData(true, "wait 6s", "wait 0.5m")]
    public void ASlowCalendarTimesTheDeathTheSameInStepsAndInAJump(bool saveBeforeLast, params string[] waits)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, calendar: """{ "type": "calendar", "id": "slow", "time_scale": 0.5 },""");
        List<PlayFact> facts = [];
        for (int i = 0; i < waits.Length; i++)
        {
            if (saveBeforeLast && i == waits.Length - 1)
            {
                runner = Reload(set, runner);
            }

            facts.AddRange(runner.Execute(waits[i], DeterministicRandom.Shared));
        }

        Assert.Equal(30_000, Assert.Single(facts.OfType<MemberDownFact>()).AtMs);
        Assert.Equal(30_000, Assert.Single(facts.OfType<BodyDefeatedFact>()).AtMs);
        Assert.Equal(80_000, Assert.Single(runner.State.Domains.Get(TacticsDomain.Section).Fallen).ExpiresAtMs);
    }

    /// <summary>A pulse due inside a step is timed there, but what happens after it, at the end of the step, is not.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamageAfterAnOffStepPulseIsTimedAtThePresent(bool reload)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, every: "\"every_ms\": 3100");
        runner.Execute("wait 3500ms", DeterministicRandom.Shared);
        if (reload)
        {
            runner = Reload(set, runner);
        }

        (_, SortedDictionary<string, TacticalBody> bodies) = Assert.Single(runner.State.Domains.Get(TacticsDomain.Section).Areas);
        string dummy = $"character:{Assert.Single(bodies["dummy"].Members).Value}";
        List<PlayFact> facts = SystemicDomain.DeliverStimulusDebug(runner, "heat", 50m, dummy, DeterministicRandom.Shared);

        Assert.Equal(3_500, Assert.Single(facts.OfType<MemberDownFact>()).AtMs);
        Assert.Equal(3_500, Assert.Single(facts.OfType<BodyDefeatedFact>()).AtMs);
        Assert.Equal(53_500, Assert.Single(runner.State.Domains.Get(TacticsDomain.Section).Fallen).ExpiresAtMs);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    public void TimersSeeTheWorldAtTheirDueTimeRegardlessOfHowTimeIsSplit(int scale)
    {
        (string[] Messages, long Death) Run(string[] waits, bool reload)
        {
            using TempModules scratch = new();
            string calendar = scale == 1 ? "" : """{ "type": "calendar", "id": "fast", "time_scale": 60 },""";
            (ModuleSet set, CampaignRunner runner) = Start(scratch, calendar, $"\"every_seconds\": {3 * scale}", probe: true);
            List<PlayFact> facts = [.. runner.Execute("arm", DeterministicRandom.Shared)];
            for (int i = 0; i < waits.Length; i++)
            {
                if (reload && i == 1)
                {
                    runner = Reload(set, runner);
                }

                facts.AddRange(runner.Execute(waits[i], DeterministicRandom.Shared));
            }

            Assert.Empty(facts.OfType<ScriptFailedFact>());
            return (facts.OfType<ScriptSaidFact>().Select(fact => fact.Text).ToArray(), Assert.Single(facts.OfType<MemberDownFact>()).AtMs);
        }

        string[] wholeJump = [scale == 1 ? "wait 1m" : "wait 1h"];
        string[] splitJump = scale == 1 ? ["wait 0.5m", "wait 0.5m"] : ["wait 30m", "wait 30m"];
        (string[] messages, long death) = Run(["wait 30s", "wait 30s"], false);
        Assert.Equal(15_000, death);
        Assert.Equal(3, messages.Length);
        Assert.StartsWith("first:12000:2:", messages[0], StringComparison.Ordinal);
        Assert.StartsWith("second:21000:0:", messages[1], StringComparison.Ordinal);
        Assert.StartsWith("third:21000:0:", messages[2], StringComparison.Ordinal);
        foreach ((string[] waits, bool reload) in new[] { (wholeJump, false), (splitJump, false), (splitJump, true), (new[] { "wait 30s", "wait 30s" }, true) })
        {
            (string[] otherMessages, long otherDeath) = Run(waits, reload);
            Assert.Equal(death, otherDeath);
            Assert.Equal(messages, otherMessages);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APartialClockStepReachesExactDeadlinesAndSurvivesReload(bool reload)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch);
        long[] deadlines = [857, 1714, 2571, 3428, 4285, 5142, 6000];
        foreach (long deadline in deadlines)
        {
            List<PlayFact> facts = [];
            ClockAdvanceResult result = runner.AdvanceClockTo(deadline, DeterministicRandom.Shared, facts);
            Assert.Equal(deadline, result.ReachedSimulationMs);
            Assert.Equal(0, result.RemainingMs);
            Assert.Null(result.StopReason);
            if (reload && deadline == 2571)
            {
                runner = Reload(set, runner);
                Assert.Equal(deadline, runner.State.Clock.PresentMs);
            }
        }

        Assert.Equal(6000, runner.State.Clock.PresentMs);
        Assert.Equal(12, runner.State.Clock.Step);
        Assert.Equal(0, runner.State.Clock.RemainderMs);
    }

    [Fact]
    public void AbsoluteClockConversionDoesNotDriftWhenTimeIsSplit()
    {
        const string calendar = """{ "type": "calendar", "id": "fractional", "time_scale": 0.3 },""";
        using TempModules a = new();
        (_, CampaignRunner whole) = Start(a, calendar);
        whole.AdvanceClockTo(10, DeterministicRandom.Shared, []);
        using TempModules b = new();
        (_, CampaignRunner split) = Start(b, calendar);
        for (int ms = 1; ms <= 10; ms++)
        {
            split.AdvanceClockTo(ms, DeterministicRandom.Shared, []);
        }

        using TempModules c = new();
        (_, CampaignRunner jumps) = Start(c, calendar);
        DiceRoller dice = new(DeterministicRandom.Shared, 1, "test.jumps");
        for (int i = 0; i < 3; i++)
        {
            jumps.JumpTime(1, "test", dice, []);
        }

        Assert.Equal(3, whole.State.Time.GameMs);
        Assert.Equal(whole.State.Time.GameMs, split.State.Time.GameMs);
        Assert.Equal(whole.State.Time.GameMs, jumps.State.Time.GameMs);
        Assert.Equal(10, jumps.State.Clock.PresentMs);
    }

    [Fact]
    public void ARegisteredDomainCanScheduleMoreWorkDuringAnAdvance()
    {
        (long[] Rolls, string[] Beats) Run(bool jump, bool reload)
        {
            using TempModules scratch = new();
            ScheduledProbeSection section = new();
            DomainRegistry registry = TalesDomains.Build([new ScheduledProbeDomain(section)]);
            (ModuleSet set, CampaignRunner runner) = Start(scratch, domains: registry);
            List<PlayFact> facts = [];
            if (jump)
            {
                runner.JumpTime(3_000, "test", new DiceRoller(DeterministicRandom.Shared, 1, "test.domain"), facts);
            }
            else
            {
                runner.AdvanceClockTo(1_500, DeterministicRandom.Shared, facts);
                if (reload)
                {
                    runner = Reload(set, runner);
                }

                runner.AdvanceClockTo(3_000, DeterministicRandom.Shared, facts);
            }

            ScheduledProbeState state = runner.State.Domains.Get(section);
            Assert.Equal(3, state.Count);
            return (state.Rolls.ToArray(), facts.OfType<TextFact>().Select(fact => fact.Text).Where(text => text.StartsWith("beat:", StringComparison.Ordinal)).ToArray());
        }

        (long[] rolls, string[] beats) = Run(false, false);
        Assert.Equal(["beat:1000", "beat:2000", "beat:3000"], beats);
        foreach ((bool jump, bool reload) in new[] { (true, false), (false, true) })
        {
            (long[] otherRolls, string[] otherBeats) = Run(jump, reload);
            Assert.Equal(rolls, otherRolls);
            Assert.Equal(beats, otherBeats);
        }
    }

    [Fact]
    public void AnAdvanceReportsWhereItStoppedAndResumesAfterASave()
    {
        using TempModules scratch = new();
        ScheduledProbeSection section = new();
        DomainRegistry registry = TalesDomains.Build([new ScheduledProbeDomain(section)]);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, domains: registry);
        List<PlayFact> facts = [];
        ClockAdvanceResult first = runner.AdvanceClockTo(5_000, DeterministicRandom.Shared, facts,
            () => runner.State.Domains.Get(section).Count == 2 ? "player" : null);
        Assert.Equal(2_000, first.ReachedSimulationMs);
        Assert.Equal(3_000, first.RemainingMs);
        Assert.Equal("player", first.StopReason);

        runner = Reload(set, runner);
        ClockAdvanceResult resumed = runner.AdvanceClockTo(first.Requested.AtMs, DeterministicRandom.Shared, facts);
        Assert.Equal(5_000, resumed.ReachedSimulationMs);
        Assert.Equal(0, resumed.RemainingMs);
        Assert.Null(resumed.StopReason);
        Assert.Equal(3, runner.State.Domains.Get(section).Count);
        Assert.Equal(["beat:1000", "beat:2000", "beat:3000"], facts.OfType<TextFact>().Select(fact => fact.Text).Where(text => text.StartsWith("beat:", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASystemicConditionKeepsItsSimulationExpiryAndCalendarPulseTimes(bool jump)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch,
            calendar: """{ "type": "calendar", "id": "fast", "time_scale": 60 },""",
            every: "\"every_seconds\": 180", probe: true);
        EntityPlace stove = EntityPlace.AreaObject("jr-camp:room", "stove");
        ResolvedEntity holder = StimulusEngine.Resolve(runner, stove)!;
        Definition hot = set.Rules!.Find(DefinitionTypes.Condition, "jr-rules:hot", out _)!;
        holder.Conditions.Find(hot)!.Expiry = ConditionExpiry.GameMs(5_000);
        holder.CommitConditions?.Invoke(holder.Conditions);
        runner.State.Domains.Get(SystemicDomain.Section).ClockIndex.Update(stove, holder.Conditions);
        List<ScriptTimer> timers = runner.State.Domains.Get(ScriptsSection.Instance).Of("jr-camp").Timers;
        timers.Add(new ScriptTimer(4_500, "second"));
        timers.Add(new ScriptTimer(6_000, "second"));
        List<PlayFact> facts = [];
        if (jump)
        {
            runner.JumpTime(360_000, "test", new DiceRoller(DeterministicRandom.Shared, 1, "test.mixed"), facts);
        }
        else
        {
            runner.AdvanceClockTo(6_000, DeterministicRandom.Shared, facts);
        }

        string[] messages = facts.OfType<ScriptSaidFact>().Select(fact => fact.Text).ToArray();
        Assert.Equal(2, messages.Length);
        Assert.StartsWith("second:4500:8:", messages[0], StringComparison.Ordinal);
        Assert.StartsWith("second:6000:8:", messages[1], StringComparison.Ordinal);
        Assert.Null(StimulusEngine.Resolve(runner, stove)!.Conditions.Find(hot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACalendarDeadlineBetweenSimulationMillisecondsDoesNotFireTheNextTimerEarly(bool reload)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch,
            calendar: """{ "type": "calendar", "id": "fast", "time_scale": 60 },""",
            every: "\"every_ms\": 45", probe: true);
        runner.State.Domains.Get(ScriptsSection.Instance).Of("jr-camp").Timers.Add(new ScriptTimer(1, "pair"));
        List<PlayFact> facts = [];
        DiceRoller dice = new(DeterministicRandom.Shared, 1, "test.fractional");
        runner.JumpTime(45, "test", dice, facts);
        Assert.Empty(facts.OfType<ScriptSaidFact>());
        Assert.Equal(0, runner.State.Clock.PresentMs);
        if (reload)
        {
            runner = Reload(set, runner);
        }

        runner.JumpTime(15, "test", dice, facts);
        Assert.Equal("pair:1:60", Assert.Single(facts.OfType<ScriptSaidFact>()).Text);
        Assert.Equal(1, runner.State.Clock.PresentMs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnExplorationStepProcessesADueTimerBeforeItsSixtySecondsFinish(bool reload)
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = Start(scratch, every: "\"every_seconds\": 300", probe: true, turn: true);
        runner.State.Domains.Get(ScriptsSection.Instance).Of("jr-camp").Timers.Add(new ScriptTimer(45_000, "second"));
        if (reload)
        {
            runner = Reload(set, runner);
        }

        List<PlayFact> facts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.StartsWith("second:45000:", Assert.Single(facts.OfType<ScriptSaidFact>()).Text, StringComparison.Ordinal);
        Assert.Equal(60_000, runner.State.Time.GameMs);
        Assert.Equal(1, runner.State.ElapsedSteps);
    }

    [Fact]
    public void ScheduledActorsAreAtTheirCurrentStationWhenAJumpedTimerReadsThem()
    {
        string[] Run(bool split, bool reload)
        {
            using TempModules scratch = new();
            (ModuleSet set, CampaignRunner runner) = Start(scratch, every: "\"every_seconds\": 300", probe: true, turn: true, scheduleProbe: true);
            List<ScriptTimer> timers = runner.State.Domains.Get(ScriptsSection.Instance).Of("jr-camp").Timers;
            timers.Add(new ScriptTimer(12_000, "actor"));
            timers.Add(new ScriptTimer(21_000, "actor"));
            List<PlayFact> facts = [];
            DiceRoller dice = new(DeterministicRandom.Shared, 1, "test.actor");
            runner.JumpTime(split ? 15_000 : 60_000, "test", dice, facts);
            if (split)
            {
                if (reload)
                {
                    runner = Reload(set, runner);
                }

                runner.JumpTime(45_000, "test", dice, facts);
            }

            return facts.OfType<ScriptSaidFact>().Select(fact => fact.Text).ToArray();
        }

        string[] expected = ["actor:12000:1:1", "actor:21000:4:1"];
        Assert.Equal(expected, Run(false, false));
        Assert.Equal(expected, Run(true, false));
        Assert.Equal(expected, Run(true, true));
    }

    [Theory]
    [InlineData(1, 19)]
    [InlineData(3, 480)]
    [InlineData(7, 140)]
    public void AnAreaRespawnsOnTimeWhenItsVisitFellOnARepeatingFractionOfADay(int days, int minute)
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, every: "\"every_seconds\": 90000", tacticsFields: $"\"respawn_days\": {days}, ");
        DiceRoller dice = new(DeterministicRandom.Shared, 1, "test.respawn");
        TacticsState tactics = runner.State.Domains.Get(TacticsDomain.Section);
        for (int day = 0; day < 12; day++)
        {
            // Arrive at this minute of a new day, then rest until the area is due and a little beyond.
            long today = runner.State.Time.GameMs % 86_400_000;
            runner.JumpTime(86_400_000 - today + (minute * 60_000L), "travel", dice, []);
            tactics.Respawn.Remove("jr-camp:room");
            runner.SyncTactics(DeterministicRandom.Shared);
            AreaRespawnState respawn = tactics.Respawn["jr-camp:room"];
            long arrived = runner.State.Time.GameMs;
            runner.JumpTime((days * 86_400_000L) - 1, "rest", dice, []);
            Assert.Equal(0, respawn.Generation);
            runner.JumpTime(1, "rest", dice, []);
            Assert.Equal(1, respawn.Generation);
            Assert.Equal(arrived + (days * 86_400_000L), runner.State.Time.GameMs);
        }
    }

    [Fact]
    public void WorkThatNeverClearsItsDeadlineStopsWithItsName()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, domains: TalesDomains.Build([new StuckDomain()]));
        RuleFailure failure = Assert.Throws<RuleFailure>(() => runner.AdvanceClockTo(1_000, DeterministicRandom.Shared, []));
        Assert.Equal("clock.stuck", failure.Diagnostic.Rule);
        Assert.Contains("stuck.beat", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Split over many calls, work without end is still found, and is not a game that never comes back (#12120).</summary>
    [Fact]
    public void WorkThatNeverClearsItsDeadlineIsFoundAcrossPauses()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, domains: TalesDomains.Build([new StuckDomain()]));
        runner.WorkPerTurn = 5_000;
        runner.Execute("wait 1s", DeterministicRandom.Shared);
        Assert.True(runner.StillPassing);
        int turns = 0;
        RuleFailure failure = Assert.Throws<RuleFailure>(() =>
        {
            for (; turns < 100; turns++)
            {
                runner.ContinuePassing(DeterministicRandom.Shared);
            }
        });
        Assert.Equal("clock.stuck", failure.Diagnostic.Rule);
        Assert.InRange(turns, 10, 30);
    }

    private sealed class StuckDomain : ITalesDomain
    {
        public string Id => "stuck_probe";
        public string Description => "Scheduled work that never clears its own deadline.";

        public void Register(DomainRegistration registration) =>
            registration.ClockWork(new ClockWork("stuck.beat", ClockPhase.Effects, _ => new ClockDeadline(ClockTimeBasis.Simulation, 500), _ => { }));
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "game.json", set, problems);
        Assert.True(state is not null && problems.Count == 0, string.Join(Environment.NewLine, problems));
        return new CampaignRunner(set.Rules!, state!);
    }

    /// <summary>A timer's own jump is added to the time that was passing, so how that time is split doesn't matter (#12117).</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(60, false)]
    [InlineData(60, true)]
    public void ATimersJumpComesOnTopHoweverTheTimeAroundItIsSplit(int scale, bool reload)
    {
        string Run(bool jump, params int[] parts)
        {
            using TempModules scratch = new();
            (ModuleSet set, CampaignRunner runner) = Start(scratch, calendar: $$"""{ "type": "calendar", "id": "paced", "time_scale": {{scale}} },""", probe: true);
            List<PlayFact> facts = [.. runner.Execute("nested-jump", DeterministicRandom.Shared)];
            DiceRoller dice = new(DeterministicRandom.Shared, 7, "nested-jump");
            foreach (int ms in parts)
            {
                if (reload)
                {
                    runner = Reload(set, runner);
                }

                if (jump)
                {
                    runner.JumpTime(ms * scale, "rest", dice, facts);
                }
                else
                {
                    facts.AddRange(runner.Advance(ms, DeterministicRandom.Shared, out long ran));
                    Assert.Equal(ms, ran);
                }
            }

            Assert.DoesNotContain(facts, fact => fact is ScriptFailedFact or RefusedFact);
            return $"{runner.State.Clock.PresentMs}/{runner.State.Time.GameMs}+{runner.State.Clock.RemainderMs}: {string.Join(",", facts.OfType<ScriptSaidFact>().Select(fact => fact.Text).Where(text => !text.StartsWith("jumped:", StringComparison.Ordinal)))}";
        }

        // 16 ms of play, or of a longer jump, and the timer's 6 ms.
        string played = $"22/{22 * scale}+16: jump:7,end:18";
        string jumped = $"22/{22 * scale}+0: jump:7,end:18";
        Assert.Equal(played, Run(false, 16));
        Assert.Equal(played, Run(false, 8, 8));
        Assert.Equal(played, Run(false, 7, 9));
        Assert.Equal(jumped, Run(true, 16));
        Assert.Equal(jumped, Run(true, 8, 8));
        Assert.Equal(jumped, Run(true, 7, 9));
    }

    [Fact]
    public void AJumpInsideAnotherReportsEachPartOnce()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = Start(scratch, probe: true);
        List<PlayFact> facts = [.. runner.Execute("nested-jump", DeterministicRandom.Shared)];
        runner.JumpTime(16, "rest", new DiceRoller(DeterministicRandom.Shared, 7, "nested-jump"), facts);
        Assert.Equal(["jumped:script:6", "jumped:rest:16"], facts.OfType<ScriptSaidFact>().Select(fact => fact.Text).Where(text => text.StartsWith("jumped:", StringComparison.Ordinal)));
    }

    /// <summary>Turn effects that continue outside a fight run on the map's creatures and the party alike, once a round, until death or the condition's own end (#12105).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AConditionThatContinuesTakesItsTurnsOnTheMap(bool jump)
    {
        using TempModules scratch = new();
        scratch.Write("jr-rules/burn.json", """
            {
              "type": "condition", "id": "burn", "name": "Burn", "values": { "amount": 1 }, "modifiers": [], "outside_combat": "continue",
              "each_turn": [{ "op": "damage", "track": "hp", "amount": "condition.amount", "to": "self" }],
              "end_of_turn": [{ "op": "if", "when": "self.hp <= 14 and self.hp > 10", "then": [{ "op": "remove_condition", "condition": "burn", "to": "self" }] }]
            }
            """);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, every: "\"every_seconds\": 3000");
        Definition burn = set.Rules!.Find(DefinitionTypes.Condition, "jr-rules:burn", out _)!;
        TacticsState tactics = runner.State.Domains.Get(TacticsDomain.Section);
        Character dummy = runner.State.Member(tactics.Areas["jr-camp:room"]["dummy"]);
        dummy.ActiveConditions.Apply(burn, values: new Dictionary<string, decimal> { ["amount"] = 4 });
        runner.State.Party[0].ActiveConditions.Apply(burn, values: new Dictionary<string, decimal> { ["amount"] = 3 });
        SystemicDomain.RebuildIndex(runner);

        void Pass(int seconds)
        {
            if (jump)
            {
                runner.JumpTime(seconds * 1_000L, "test", new DiceRoller(DeterministicRandom.Shared, 1, "test"), []);
            }
            else
            {
                runner.Execute($"wait {seconds}s", DeterministicRandom.Shared);
            }
        }

        // Rounds are three seconds here.
        Pass(4);
        Assert.Equal(((decimal?)17, (decimal?)6), (runner.State.Party[0].Tracks["hp"].Current, dummy.Tracks["hp"].Current));
        Pass(5);
        Assert.Equal(14, runner.State.Party[0].Tracks["hp"].Current);
        Assert.False(runner.State.Party[0].ActiveConditions.Contains(burn));
        Assert.Equal(9_000, Assert.Single(tactics.Fallen).ExpiresAtMs - 50_000);
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string calendar = "", string every = "\"every_seconds\": 3", bool probe = false, bool turn = false, bool scheduleProbe = false, DomainRegistry? domains = null, string tacticsFields = "")
    {
        scratch.Module("jr-art", "assets");
        scratch.Module("jr-rules", "ruleset");
        scratch.Module("jr-camp", "campaign", requires: TempModules.Require("jr-rules", "^0.1.0") + ", " + TempModules.Require("jr-art", "^0.1.0"));
        if (probe)
        {
            scratch.Manifest("jr-camp", """
                { "format": 1, "id": "jr-camp", "kind": "campaign", "version": "0.1.0", "title": "Jump Probe",
                  "requires": [{ "id": "jr-rules", "version": "^0.1.0" }, { "id": "jr-art", "version": "^0.1.0" }],
                  "provenance": "Test.", "scripts": { "files": ["scripts/probe.ts"] } }
                """);
            scratch.Write("jr-camp/scripts/out/probe.js", """
                function observe(label) {
                    const body = tactics()?.bodies.find(body => body.id === "dummy");
                    const hp = body?.members[0] ? character(body.members[0]).vitals.tracks.hp.current : 0;
                    say(`${label}:${read("campaign.now_ms")}:${hp}:${roll(100)}`);
                }
                command("nested-jump", () => { after(7, "jump_once"); after(18, "observe_end"); });
                timer("jump_once", () => { const now = read("campaign.now_ms"); const scale = slice("calendar").game_ms / now; say(`jump:${now}`); op({ op: "advance_time", minutes: 6 * scale / 60000 }); });
                timer("observe_end", () => { say("end:" + read("campaign.now_ms")); });
                on("clock.jumped", (event) => { if (event.delta_game_ms < 100 && event.reason !== "test") { say(`jumped:${event.reason}:${event.delta_game_ms}`); } });
                command("arm", () => { after(12000, "first"); after(21000, "second"); });
                timer("first", () => { observe("first"); after(9000, "third"); });
                timer("second", () => observe("second"));
                timer("third", () => observe("third"));
                timer("actor", () => { const actor = area_actors().find(item => item.id === "jr-camp.room.watcher"); say(`actor:${read("campaign.now_ms")}:${actor?.x}:${actor?.y}`); });
                timer("pair", () => { say(`pair:${read("campaign.now_ms")}:${slice("calendar").game_ms}`); });
                """);
        }
        scratch.Write("jr-rules/rules.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Health", "min": "0", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "hero", "name": "Hero", "levels": [{ "xp": 0, "hp": "20" }], "actions": [] },
              { "type": "character-creation", "id": "start", "name": "Start", "default": true, "attributes": ["might"], "attribute_roll": "10" },
              { "type": "stimulus", "id": "heat", "name": "Heat", "default_track": "hp" },
              { "type": "condition", "id": "hot", "name": "Hot", EVERY, "emit": [{ "stimulus": "heat", "amount": 2, "to": "adjacent" }] },
              { "type": "action", "id": "poke", "name": "Poke", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "1" }] },
              {
                "type": "combat", "id": "fight", "name": "Fight", "round_seconds": 3, "track": "hp", "defeated": "self.hp <= 0", "dead": "never",
                "initiative": "1d10", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "budget": [{ "id": "action", "per_turn": 1 }]
              },
              { "type": "character", "id": "dummy", "name": "Dummy", "vitals": { "tracks": { "hp": "10" } }, "stats": { "might": 10 }, "combat": { "actions": [{ "action": "poke", "name": "Poke" }] } },
              { "type": "body", "id": "hero_body", "name": "Hero", "faction": "party", "step_ms": 500, "turn_ms": 250, "actions": [] },
              { "type": "body", "id": "dummy_body", "name": "Dummy", "faction": "dummies", "step_ms": 500, "turn_ms": 250, "actions": [] }
            ]
            """.Replace("EVERY", every, StringComparison.Ordinal));
        scratch.Write("jr-camp/camp.json", """
            [
              CALENDAR
              {
                "type": "character", "id": "hero",
                "name": "Hero", "race": "jr-rules:human",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "might": 10 },
                "progression": { "creation": "jr-rules:start", "levels": [{ "class": "jr-rules:hero", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "campaign", "id": "camp", "name": "Jump", "clock": { "mode": "stepped", "step_ms": 500 },
                "start": { "area": "room", "entry": "start" }, "party": { "min": 1, "max": 1 }, "starting_party": ["hero"]
              },
              {
                "type": "area", "id": "room", "name": "Room", "clock": { "mode": "stepped" },
                "map": [
                  "+--+--+--+--+--+",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+  +  +  +  +  +",
                  "|              |",
                  "+--+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [{ "id": "stove", "name": "Stove", "at": [2, 2], "tags": ["stove"], "conditions": ["jr-rules:hot"] }]
              },
              {
                "type": "tactics", "id": "room_tactics", "area": "room", "corpse_ttl_ms": 50000, "factions": { "party": {}, "dummies": {} },
                "bodies": [
                  { "id": "party", "body": "jr-rules:hero_body", "party": true },
                  { "id": "dummy", "body": "jr-rules:dummy_body", "name": "Dummy", "at": [3, 2], "facing": "south", "members": [{ "character": "jr-rules:dummy" }] }
                ]
              }
            ]
            """.Replace("CALENDAR", calendar, StringComparison.Ordinal)
                .Replace("\"corpse_ttl_ms\"", tacticsFields + "\"corpse_ttl_ms\"", StringComparison.Ordinal)
                .Replace("\"mode\": \"stepped\"", turn ? "\"mode\": \"turn\"" : "\"mode\": \"stepped\"", StringComparison.Ordinal));
        if (turn)
        {
            string path = Path.Combine(scratch.Root, "jr-camp", "camp.json");
            JsonArray definitions = JsonNode.Parse(File.ReadAllText(path))!.AsArray();
            JsonNode tactics = definitions.Single(node => node?["type"]?.GetValue<string>() == "tactics")!;
            definitions.Remove(tactics);
            if (scheduleProbe)
            {
                JsonNode area = definitions.Single(node => node?["type"]?.GetValue<string>() == "area")!;
                area["characters"] = JsonNode.Parse("""
                    [{ "id": "watcher", "name": "Watcher", "position": { "at": [1, 1] }, "look": { "sprite": "jr-art:watcher" }, "services": { "talk": "greet" },
                       "behavior": { "movement": "script", "schedule": [{ "when": "campaign.hour >= 9.005", "at": [4, 1], "movement": "still" }] } }]
                    """);
                definitions.Add(JsonNode.Parse("""{ "type": "event", "id": "greet", "kind": "text", "text": "Hello." }"""));
                scratch.Write("jr-art/watcher.json", """
                    { "type": "asset", "id": "watcher", "media": "sheet", "file": "watcher.png", "frame_size": [1, 1], "faces": "right", "height": 1 }
                    """);
                File.WriteAllBytes(Path.Combine(scratch.Root, "jr-art", "watcher.png"), TestFiles.SolidPng(1, 1, 255, 255, 255));
            }

            File.WriteAllText(path, definitions.ToJsonString());
        }

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "jr-camp"), [scratch.Root], domains: domains ?? TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
