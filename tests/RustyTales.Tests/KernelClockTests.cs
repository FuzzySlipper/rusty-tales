using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// The fixed-step game clock (#11538): results don't depend on how time is
/// chunked, the dice of a step are keyed by its index, a save mid-step resumes
/// where it stopped, and <c>tales play</c> drives it with <c>wait</c>,
/// <c>pause</c>, <c>resume</c>, <c>hold</c> and <c>release</c>. It runs on the
/// signal-beacon test domain, whose clock step burns fuel with a keyed roll.
/// </summary>
public sealed class KernelClockTests
{
    private const string RealTime = """{ "mode": "real_time", "step_ms": 20 }""";

    private const string BurningBeacons = """
        [
          { "type": "beacon", "id": "hill", "name": "Hill", "links": ["tower"], "burn_ms": 900 },
          { "type": "beacon", "id": "tower", "name": "Tower", "burn_ms": 1500 },
          { "type": "beacon", "id": "coast", "name": "Coast", "burn_ms": 700 }
        ]
        """;

    /// <summary>A command, then the time that passes before the next one.</summary>
    private readonly record struct Segment(string Command, int WaitMs);

    /// <summary>A session whose waits are whole 30 Hz and 60 Hz frames (multiples of 100 ms).</summary>
    private static readonly Segment[] FrameSession =
    [
        new("light tale:hill", 1000),
        new("hold bellows", 300),
        new("release bellows", 2100),
        new("light tale:coast", 200),
        new("light tale:hill", 1800),
    ];

    private static readonly Segment[] Session =
    [
        new("light tale:hill", 1013),
        new("hold bellows", 333),
        new("release bellows", 2057),
        new("light tale:coast", 250),
        new("light tale:hill", 1777),
    ];

    [Fact]
    public void TheSameTimeChunkedAnyWayRunsTheSameSteps()
    {
        using TempModules modules = new();
        string campaign = DomainContractTests.WriteBeacons(modules, BurningBeacons, RealTime);

        (string facts, string save) whole = Run(campaign, (runner, ms) => runner.Advance(ms, DeterministicRandom.Shared));
        (string facts, string save) byMillisecond = Run(campaign, (runner, ms) => Chunks(ms, Enumerable.Repeat(1, ms)).SelectMany(chunk => runner.Advance(chunk, DeterministicRandom.Shared)).ToList());
        (string facts, string save) scripted = Run(campaign, (runner, ms) => runner.Execute($"wait {ms}ms", DeterministicRandom.Shared));

        Assert.Contains("Hill burns out", whole.facts, StringComparison.Ordinal);
        Assert.Contains("Coast burns out", whole.facts, StringComparison.Ordinal);
        Assert.Contains("\"remainder_ms\"", whole.save, StringComparison.Ordinal);
        foreach ((string facts, string save) other in new[] { byMillisecond, scripted })
        {
            Assert.Equal(whole.facts, other.facts);
            Assert.Equal(whole.save, other.save);
        }

        // Host frames: a whole number of 30 Hz and 60 Hz frames per wait, as the Engine admits them, no chunk cut short.
        (string facts, string save) wholeFrames = Run(campaign, (runner, ms) => runner.Advance(ms, DeterministicRandom.Shared), FrameSession);
        (string facts, string save) at30Hz = Run(campaign, HostFrames(30), FrameSession);
        (string facts, string save) at60Hz = Run(campaign, HostFrames(60), FrameSession);
        Assert.Contains("burns out", wholeFrames.facts, StringComparison.Ordinal);
        Assert.Equal(wholeFrames.facts, at30Hz.facts);
        Assert.Equal(wholeFrames.save, at30Hz.save);
        Assert.Equal(wholeFrames.facts, at60Hz.facts);
        Assert.Equal(wholeFrames.save, at60Hz.save);
    }

    [Fact]
    public void AStepsDiceAreKeyedByItsIndexNotTheCommandCount()
    {
        using TempModules modules = new();
        string campaign = DomainContractTests.WriteBeacons(modules, BurningBeacons, RealTime);

        // Extra refused commands move the command count, not the clock's dice.
        (string plain, _) = Run(campaign, (runner, ms) => runner.Advance(ms, DeterministicRandom.Shared));
        (string padded, _) = Run(campaign, (runner, ms) =>
        {
            runner.Execute("light tale:nowhere", DeterministicRandom.Shared);
            return runner.Advance(ms, DeterministicRandom.Shared).Where(fact => fact is not RefusedFact).ToList();
        });
        Assert.Equal(plain, padded);

        // Guttering (a 1 in 20 roll per step) makes Coast burn out earlier than its 700 ms alone would.
        Assert.DoesNotContain("Coast burns out at 3360 ms", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void ASaveTakenBetweenStepsResumesTheSameClock()
    {
        using TempModules modules = new();
        string campaign = DomainContractTests.WriteBeacons(modules, BurningBeacons, RealTime);
        (ModuleSet set, CampaignRunner straight) = Start(campaign);
        straight.Execute("light tale:hill", DeterministicRandom.Shared);
        straight.Advance(510, DeterministicRandom.Shared);
        List<PlayFact> straightTail = straight.Advance(1490, DeterministicRandom.Shared);

        (_, CampaignRunner first) = Start(campaign);
        first.Execute("light tale:hill", DeterministicRandom.Shared);
        first.Advance(510, DeterministicRandom.Shared);
        Assert.Equal(25, first.Step);
        Assert.Equal(10, first.State.Clock.RemainderMs);
        string midStep = SaveFile.ToJson(first.State, set);
        Assert.Contains("\"clock\": {", midStep, StringComparison.Ordinal);

        List<ModuleDiagnostic> problems = [];
        CampaignState loaded = SaveFile.Read(Encoding.UTF8.GetBytes(midStep), "mid.json", set, problems)!;
        Assert.Empty(problems);
        CampaignRunner resumed = new(set.Rules!, loaded);
        Assert.Equal(25, resumed.Step);
        Assert.Equal(10, resumed.State.Clock.RemainderMs);
        List<PlayFact> resumedTail = resumed.Advance(1490, DeterministicRandom.Shared);

        Assert.Equal(Describe(straightTail), Describe(resumedTail));
        Assert.Equal(SaveFile.ToJson(straight.State, set), SaveFile.ToJson(resumed.State, set));
    }

    [Fact]
    public void ASaveWhoseClockIsntWholeStepsIsRefused()
    {
        using TempModules modules = new();
        string campaign = DomainContractTests.WriteBeacons(modules, BurningBeacons, RealTime);
        (ModuleSet set, CampaignRunner runner) = Start(campaign);
        runner.Advance(45, DeterministicRandom.Shared);
        string json = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"elapsed_ms\": 40", json, StringComparison.Ordinal);

        List<ModuleDiagnostic> problems = [];
        SaveFile.Read(Encoding.UTF8.GetBytes(json.Replace("\"elapsed_ms\": 40", "\"elapsed_ms\": 45", StringComparison.Ordinal)), "bad.json", set, problems);
        ModuleDiagnostic problem = Assert.Single(problems);
        Assert.Equal("$.sections.clock.state.elapsed_ms", problem.JsonPath);
        Assert.Contains("20 ms clock steps", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PauseHoldsTimeAndHeldInputsReachEveryStep()
    {
        using TempModules modules = new();
        string campaign = DomainContractTests.WriteBeacons(modules, BurningBeacons, RealTime);
        (_, CampaignRunner runner) = Start(campaign);
        runner.Execute("light tale:coast", DeterministicRandom.Shared);
        runner.Advance(30, DeterministicRandom.Shared);

        Assert.Empty(runner.Execute("pause", DeterministicRandom.Shared));
        Assert.Empty(runner.Advance(5000, DeterministicRandom.Shared));
        TextFact paused = Assert.IsType<TextFact>(Assert.Single(runner.Execute("wait 5s", DeterministicRandom.Shared)));
        Assert.Contains("paused", paused.Describe(), StringComparison.Ordinal);
        Assert.Equal(1, runner.Step);
        Assert.Equal(10, runner.State.Clock.RemainderMs);

        runner.Execute("resume", DeterministicRandom.Shared);
        runner.Execute("hold bellows", DeterministicRandom.Shared);
        Assert.Empty(runner.Execute("wait 5s", DeterministicRandom.Shared));
        Assert.Equal(251, runner.Step);
        runner.Execute("release", DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("wait 1s", DeterministicRandom.Shared), fact => fact.Kind == "beacon_out");
    }

    [Fact]
    public void ATurnBasedAreaRefusesWaitAndKeepsTickAsATurn()
    {
        using TempModules modules = new();
        string campaign = DomainContractTests.WriteBeacons(modules, BurningBeacons);
        (_, CampaignRunner runner) = Start(campaign);
        RefusedFact refused = Assert.IsType<RefusedFact>(Assert.Single(runner.Execute("wait 500ms", DeterministicRandom.Shared)));
        Assert.Contains("turn-based", refused.Reason, StringComparison.Ordinal);
        Assert.Empty(runner.Advance(1000, DeterministicRandom.Shared));
        Assert.Equal(0, runner.Step);

        long commands = runner.State.Commands;
        runner.Execute("tick", DeterministicRandom.Shared);
        Assert.Equal(commands + 1, runner.State.Commands);
    }

    [Theory]
    [InlineData("500ms", 500)]
    [InlineData("1.2s", 1200)]
    [InlineData("2s", 2000)]
    [InlineData("0.0005s", null)]
    [InlineData("500", null)]
    [InlineData("-5ms", null)]
    public void DurationsAreWholeMilliseconds(string text, int? ms)
    {
        Assert.Equal(ms, CampaignRunner.ParseDuration(text));
    }

    [Theory]
    [InlineData(15, 30, 500)]
    [InlineData(30, 60, 500)]
    [InlineData(30, 30, 1000)]
    [InlineData(1, 30, 33)]
    [InlineData(2, 30, 66)]
    [InlineData(3, 30, 100)]
    public void HostStepsAddUpExactly(int frames, int hertz, int ms)
    {
        HostSteps steps = new();
        int total = 0;
        for (int i = 0; i < frames; i++)
        {
            total += steps.Milliseconds(1, 1.0 / hertz);
        }

        Assert.Equal(ms, total);
    }

    [Fact]
    public void HalfASecondOfFramesAtEitherRateIsWait500ms()
    {
        using TempModules modules = new();
        string campaign = DomainContractTests.WriteBeacons(modules, BurningBeacons, RealTime);
        string Frames(int frames, int hertz)
        {
            (ModuleSet set, CampaignRunner runner) = Start(campaign);
            runner.Execute("light tale:coast", DeterministicRandom.Shared);
            HostSteps host = new();
            List<PlayFact> facts = [];
            for (int i = 0; i < frames; i++)
            {
                facts.AddRange(runner.Advance(host.Milliseconds(1, 1.0 / hertz), DeterministicRandom.Shared));
            }

            Assert.Equal(25, runner.Step);
            Assert.Equal(0, runner.State.Clock.RemainderMs);
            return Describe(facts) + "\n" + SaveFile.ToJson(runner.State, set);
        }

        (ModuleSet waitSet, CampaignRunner waited) = Start(campaign);
        waited.Execute("light tale:coast", DeterministicRandom.Shared);
        string byWait = Describe(waited.Execute("wait 500ms", DeterministicRandom.Shared)) + "\n" + SaveFile.ToJson(waited.State, waitSet);
        Assert.Equal(byWait, Frames(15, 30));
        Assert.Equal(byWait, Frames(30, 60));
    }

    [Fact]
    public void TalesPlayWaitsPausesHoldsAndSavesMidClock()
    {
        using TempModules modules = new();
        DomainContractTests.WriteBeacons(modules, BurningBeacons, """{ "mode": "real_time", "step_ms": 20 }""");
        modules.Write("burn.script", """
            light tale:hill
            wait 500ms
            pause
            wait 2s
            resume
            hold bellows
            wait 1.5s
            release bellows
            wait 330ms
            tick
            wait 1200ms
            wait 30ms
            """);
        modules.Write("after.script", """
            light tale:coast
            wait 1s
            wait 2s
            """);

        StringBuilder transcript = new();
        Tales(modules, transcript, "play", "--campaign", "tale", "--modules", ".", "--script", "burn.script", "--save", "mid.save.json");
        transcript.AppendLine("$ mid.save.json clock");
        transcript.AppendLine(File.ReadAllLines(Path.Combine(modules.Root, "mid.save.json")).SkipWhile(line => !line.Contains("\"elapsed_ms\"", StringComparison.Ordinal)).Take(2).Aggregate((a, b) => a + "\n" + b));
        transcript.AppendLine();
        Tales(modules, transcript, "play", "--campaign", "tale", "--modules", ".", "--load", "mid.save.json", "--script", "after.script");
        Golden.Verify("clock-play.txt", transcript.ToString());
    }

    private static void Tales(TempModules modules, StringBuilder transcript, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, modules.Root, DomainContractTests.Domains);
        transcript.AppendLine($"$ tales {string.Join(' ', args)}");
        transcript.Append(output.ToString());
        transcript.AppendLine($"[exit {code}]");
        transcript.AppendLine();
    }

    /// <summary>Runs <see cref="Session"/>, passing each wait to <paramref name="wait"/>; returns every fact and the final save.</summary>
    private static (string Facts, string Save) Run(string campaign, Func<CampaignRunner, int, List<PlayFact>> wait, Segment[]? session = null)
    {
        (ModuleSet set, CampaignRunner runner) = Start(campaign);
        List<PlayFact> facts = [];
        foreach (Segment segment in session ?? Session)
        {
            facts.AddRange(runner.Execute(segment.Command, DeterministicRandom.Shared));
            facts.AddRange(wait(runner, segment.WaitMs));
        }

        return (Describe(facts), SaveFile.ToJson(runner.State, set));
    }

    /// <summary>Feeds each wait as whole host frames at <paramref name="hertz"/>, one admitted step a frame, through one <see cref="HostSteps"/>.</summary>
    private static Func<CampaignRunner, int, List<PlayFact>> HostFrames(int hertz)
    {
        HostSteps host = new();
        return (runner, ms) =>
        {
            Assert.Equal(0, ms * hertz % 1000);
            List<PlayFact> facts = [];
            int fed = 0;
            for (int frame = 0; frame < ms * hertz / 1000; frame++)
            {
                int chunk = host.Milliseconds(1, 1.0 / hertz);
                fed += chunk;
                facts.AddRange(runner.Advance(chunk, DeterministicRandom.Shared));
            }

            Assert.Equal(ms, fed);
            return facts;
        };
    }

    private static IEnumerable<int> Chunks(int total, IEnumerable<int> sizes)
    {
        int left = total;
        foreach (int size in sizes)
        {
            if (left == 0)
            {
                yield break;
            }

            int chunk = Math.Min(size, left);
            left -= chunk;
            yield return chunk;
        }
    }

    private static string Describe(IEnumerable<PlayFact> facts) => string.Join('\n', facts.Select(fact => fact.Describe()));

    private static (ModuleSet Set, CampaignRunner Runner) Start(string campaign)
    {
        ModuleSet set = ModuleLoader.Load(campaign, [], domains: DomainContractTests.Domains);
        Assert.True(set.Diagnostics.Count == 0, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition tale = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, tale, CampaignRunner.StartingParty(rules, tale)!, seed: 3);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }
}
