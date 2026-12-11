using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>
/// The tactics domain's behavior machines: the skirmish's walled orchard, where a warden
/// patrols, notices, chases and searches, and the crawler's ossuary, where a sniper holds
/// its range and a rat flees (<c>Fixtures/tactics</c>, in orchard.json, ossuary.json and
/// tactics-rules/behaviors.json).
/// </summary>
public sealed class TacticsBehaviorTests
{
    private static string Fixtures => TacticsMovementTests.Fixtures;

    private static string Crawler => TacticsMovementTests.Crawler;

    private static string Skirmish => Path.Combine(Fixtures, "tactics-skirmish");

    private static string OrchardScript => CampaignTests.Script("tactics-orchard.script");

    private static string OssuaryScript => CampaignTests.Script("tactics-ossuary.script");

    [Fact]
    public void TheOrchardWardenPatrolsNoticesChasesAndSearches()
    {
        using TempModules scratch = new();
        string transcript = CliTranscript.Run(scratch.Root, ["play", "--campaign", Skirmish, "--modules", Fixtures, "--seed", "1", "--script", OrchardScript]);
        foreach (string change in new[] { "from patrol to alert", "from alert to chase", "from chase to search", "from search to chase" })
        {
            Assert.Contains(change, transcript, StringComparison.Ordinal);
        }

        Golden.Verify("tactics-orchard-play.txt", transcript);
    }

    [Fact]
    public void TheOssuarySniperHoldsItsRangeAndTheRatFlees()
    {
        using TempModules scratch = new();
        string transcript = CliTranscript.Run(scratch.Root,
            ["module", "validate", Path.Combine(Fixtures, "tactics-rules"), "--modules", Fixtures],
            ["play", "--campaign", Crawler, "--modules", Fixtures, "--seed", "1", "--script", OssuaryScript]);
        Assert.Contains("Carrion rat goes from watch to flee", transcript, StringComparison.Ordinal);
        Assert.Contains("Bone sniper steps from [3, 1] to [4, 1]", transcript, StringComparison.Ordinal);
        Golden.Verify("tactics-ossuary-play.txt", transcript);
    }

    [Fact]
    public void ASaveTakenWhileAWardenSearchesResumesExactly()
    {
        using TempModules scratch = new();
        string[] lines = File.ReadAllLines(OrchardScript).Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        int split = Array.IndexOf(lines, "wait 1100ms") + 1;
        Assert.True(split > 0);
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);

        JsonElement whole = TacticsMovementTests.Play(scratch, "--campaign", Skirmish, "--seed", "1", "--script", OrchardScript, "--save", "whole.json");
        TacticsMovementTests.Play(scratch, "--campaign", Skirmish, "--seed", "1", "--script", "first.script", "--save", "half.json");
        Assert.Contains("\"state\": \"search\"", File.ReadAllText(Path.Combine(scratch.Root, "half.json")), StringComparison.Ordinal);
        JsonElement resumed = TacticsMovementTests.Play(scratch, "--campaign", Skirmish, "--load", "half.json", "--script", "second.script", "--save", "resumed.json");

        List<string> resumedSteps = TacticsMovementTests.Steps(resumed);
        Assert.Equal(TacticsMovementTests.Steps(whole).TakeLast(resumedSteps.Count).ToList(), resumedSteps);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
    }

    [Theory]
    [InlineData("orchard")]
    [InlineData("ossuary")]
    public void BehaviorsRunTheSameHoweverTimeIsChunked(string fixture)
    {
        (string campaign, string script) = fixture == "orchard" ? (Skirmish, OrchardScript) : (Crawler, OssuaryScript);
        string whole = TacticsMovementTests.Run(ms => [ms], script, campaign);
        Assert.Contains("goes from", whole, StringComparison.Ordinal);
        Assert.Equal(whole, TacticsMovementTests.Run(ms => Enumerable.Repeat(1, ms), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 30), script, campaign));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 60), script, campaign));
    }

    [Fact]
    public void ASearchWithNowhereToLookWandersTheSameHoweverTimeIsChunked()
    {
        // A warden that starts out searching, with no foe seen, wanders: each step it picks
        // from its keyed stream for that millisecond.
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string behaviors = Path.Combine(modules.Root, "tactics-rules", "behaviors.json");
        File.WriteAllText(behaviors, File.ReadAllText(behaviors).Replace("\"start\": \"patrol\"", "\"start\": \"search\"", StringComparison.Ordinal).Replace("\"give_up_ms\": 2400", "\"give_up_ms\": 99999", StringComparison.Ordinal));
        string script = Path.Combine(modules.Root, "wander.script");
        File.WriteAllLines(script, ["interact", "interact", "wait 4s", "bodies"]);
        string campaign = Path.Combine(modules.Root, "tactics-skirmish");

        string whole = TacticsMovementTests.Run(ms => [ms], script, campaign, modules.Root);
        List<string> steps = whole.Split('\n').Where(line => line.Contains("Orchard warden steps from", StringComparison.Ordinal)).ToList();
        Assert.True(steps.Count >= 5, whole);
        Assert.True(steps.Select(line => line[line.IndexOf("to [", StringComparison.Ordinal)..]).Distinct().Count() >= 3, whole);
        Assert.Equal(whole, TacticsMovementTests.Run(ms => Enumerable.Repeat(1, ms), script, campaign, modules.Root));
        Assert.Equal(whole, TacticsMovementTests.Run(ms => TacticsMovementTests.Frames(ms, 60), script, campaign, modules.Root));
    }

    [Fact]
    public void AHookRegisteredInCSharpHoldsBackATransition()
    {
        // A drill that never lets a body give chase: the warden notices the squad, but stays alert.
        (_, CampaignRunner runner) = TacticsMovementTests.Start(Skirmish, domains: TalesDomains.Build([new NoChase()]));
        List<PlayFact> facts = [];
        foreach (string line in new[] { "interact", "interact", "forward" })
        {
            facts.AddRange(runner.Execute(line, DeterministicRandom.Shared));
        }

        facts.AddRange(runner.Advance(600, DeterministicRandom.Shared));
        facts.AddRange(runner.Execute("forward", DeterministicRandom.Shared));
        facts.AddRange(runner.Advance(3000, DeterministicRandom.Shared));
        List<BehaviorStateFact> changes = facts.OfType<BehaviorStateFact>().ToList();
        Assert.Contains(changes, change => change.To == "alert");
        Assert.DoesNotContain(changes, change => change.To == "chase");
    }

    [Theory]
    [InlineData("\"start\": \"wait\"", "\"start\": \"lurk\"", "start names a state")]
    [InlineData("{ \"state\": \"keep_off\", \"when\"", "{ \"state\": \"keep_away\", \"when\"", "'keep_away' isn't one of this behavior's states")]
    [InlineData("\"wait\": { \"do\": \"alert\",", "\"wait\": { \"do\": \"alert\", \"min\": 1,", "min is for a state that does hold_range, not alert")]
    [InlineData("\"min\": 2, \"max\": 3", "\"min\": 3, \"max\": 2", "max is at least min")]
    [InlineData("\"min\": 2, \"max\": 3", "\"max\": 1", "max is at least min (2, the default)")]
    [InlineData("\"parameters\": { \"give_up_ms\": 2400 }", "\"parameters\": { \"distance\": 2400 }", "behavior.distance is what the body knows as it thinks")]
    [InlineData("\"when\": \"behavior.since_seen_ms > 2000\"", "\"when\": \"behavior.patience > 2000\"", "'patience' is not a parameter of this behavior")]
    public void BehaviorsAreCheckedWhenTheyRead(string find, string replace, string expected)
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string behaviors = Path.Combine(modules.Root, "tactics-rules", "behaviors.json");
        string text = File.ReadAllText(behaviors);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(behaviors, text.Replace(find, replace, StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Contains(expected, TacticsMovementTests.Report(set), StringComparison.Ordinal);
    }

    [Fact]
    public void AMaxNoLessThanTheDefaultMinReadsClean()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string behaviors = Path.Combine(modules.Root, "tactics-rules", "behaviors.json");
        File.WriteAllText(behaviors, File.ReadAllText(behaviors).Replace("\"min\": 2, \"max\": 3", "\"max\": 2", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.DoesNotContain("max is at least min", TacticsMovementTests.Report(set), StringComparison.Ordinal);
    }

    [Fact]
    public void AChaserGoesAroundABodyInItsWay()
    {
        // A thicket that hides nothing stands in the warden's straight way to the squad: it
        // goes round by the north rather than trying the thicket's cell forever.
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        Rewrite(Path.Combine(modules.Root, "tactics-rules", "behaviors.json"), "\"blocks\": [\"sight\"]", "\"blocks\": []");
        Rewrite(Path.Combine(modules.Root, "tactics-skirmish", "orchard.json"), "\"at\": [2, 1], \"facing\": \"east\"", "\"at\": [5, 2], \"facing\": \"east\"");
        Rewrite(Path.Combine(modules.Root, "tactics-skirmish", "orchard.json"), "\"at\": [6, 0], \"facing\": \"west\", \"route\": [[6, 0], [5, 0], [5, 1], [6, 1]],", "\"at\": [6, 2], \"facing\": \"west\",");
        string script = Path.Combine(modules.Root, "detour.script");
        File.WriteAllLines(script, ["interact", "interact", "forward", "wait 4s", "bodies"]);

        string transcript = TacticsMovementTests.Run(ms => [ms], script, Path.Combine(modules.Root, "tactics-skirmish"), modules.Root);
        Assert.Contains("Orchard warden goes from alert to chase", transcript, StringComparison.Ordinal);
        Assert.Contains("Orchard warden steps from [6, 2] to [6, 1]", transcript, StringComparison.Ordinal);
        Assert.Contains("Orchard warden steps from [5, 1] to [4, 1]", transcript, StringComparison.Ordinal);
    }

    [Fact]
    public void AFleeingBodyTakesAnotherWayWhenItsBestIsTaken()
    {
        // The rat's best way off (east, still in line) is a thicket's cell: it backs off north instead.
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string ossuary = Path.Combine(modules.Root, "tactics-crawler", "ossuary.json");
        Rewrite(ossuary, "\"at\": [2, 0], \"facing\": \"south\"", "\"at\": [3, 1], \"facing\": \"west\"");
        Rewrite(ossuary, "{ \"id\": \"sniper\", \"body\": \"tactics-rules:archer\", \"name\": \"Bone sniper\", \"at\": [5, 1], \"facing\": \"west\", \"behavior\": \"tactics-rules:sniper\" }", "{ \"id\": \"thicket\", \"body\": \"tactics-rules:thicket\", \"at\": [4, 1], \"facing\": \"west\" }");
        string script = Path.Combine(modules.Root, "flee.script");
        File.WriteAllLines(script, ["interact", "interact", "forward", "wait 2s", "bodies"]);

        string transcript = TacticsMovementTests.Run(ms => [ms], script, Path.Combine(modules.Root, "tactics-crawler"), modules.Root);
        Assert.Contains("Carrion rat goes from watch to flee", transcript, StringComparison.Ordinal);
        Assert.Contains("Carrion rat steps from [3, 1] to [3, 0]", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain("Carrion rat steps from [3, 1] to [4, 1]", transcript, StringComparison.Ordinal);
    }

    private static void Rewrite(string path, string find, string replace)
    {
        string text = File.ReadAllText(path);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(path, text.Replace(find, replace, StringComparison.Ordinal));
    }

    [Fact]
    public void ThePartyBodyCantTakeABehavior()
    {
        using TempModules modules = new();
        TacticsMovementTests.CopyFixtures(modules);
        string ossuary = Path.Combine(modules.Root, "tactics-crawler", "ossuary.json");
        File.WriteAllText(ossuary, File.ReadAllText(ossuary).Replace("\"party\": true }", "\"party\": true, \"behavior\": \"tactics-rules:skittish\" }", StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tactics-crawler"), [modules.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.Contains("only other bodies take a behavior", TacticsMovementTests.Report(set), StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaDescribesBehaviorsAndTheirHooks()
    {
        string behavior = Schema("tactical_behavior");
        foreach (string field in new[] { "states (required)", "do (required)", "to (optional)", "think_ms (optional)" })
        {
            Assert.Contains(field, behavior, StringComparison.Ordinal);
        }

        Assert.Contains("behavior (optional)", Schema("tactics"), StringComparison.Ordinal);
        string scripts = Schema("scripts");
        Assert.Contains("tactics.behavior_guard(", scripts, StringComparison.Ordinal);
        Assert.Contains("tactics.behavior_score(", scripts, StringComparison.Ordinal);
        Assert.Contains("TacticalFoe {", scripts, StringComparison.Ordinal);
    }

    private static string Schema(string topic)
    {
        using StringWriter output = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", topic], output, Rules.RepositoryRoot));
        return output.ToString();
    }

    /// <summary>A native-style domain that answers the behavior guard in C#: no body ever moves to a chase state.</summary>
    private sealed class NoChase : ITalesDomain
    {
        public string Id => "no-chase";

        public string Description => "Test drill: never give chase.";

        public void Register(DomainRegistration domain) =>
            domain.Hook(TacticsHooks.BehaviorGuard, "no-chase.guard", "Never move to a chase.", (_, query) =>
                query.At.To == "chase" ? new BehaviorGuardAnswer(false) : null);
    }
}
